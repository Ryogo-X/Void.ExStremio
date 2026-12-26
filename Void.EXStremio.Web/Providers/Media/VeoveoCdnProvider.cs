using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media {
    class VeoveoCdnProvider : MediaProviderBase, IMediaProvider, IProxifiedMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string apiUri = "https://api.rstprgapipt.com/";
        const string contentBaseUri = "https://api.rstprgapipt.com/content-router/r/";
        const string imdbBaseUri = "https://api.rstprgapipt.com/balancer-api/iframe?imdb=[ID]";
        const string kpBaseUri = "https://api.rstprgapipt.com/balancer-api/iframe?kp=[ID]";

        const string apiBaseUri = "https://api.rstprgapipt.com/balancer-api/proxy/playlists";
        const string apiEpisodesUri = "/catalog-api/episodes?content-id=[CNT_ID]";

        readonly string CACHE_KEY_ID;


        readonly ILogger<VeoveoCdnProvider> logger;

        public override string ServiceName {
            get { return "VeoVeo"; }
        }

        public VeoveoCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<VeoveoCdnProvider> logger) : base(httpClientFactory, cache) { 
            this.logger = logger;

            CACHE_KEY_ID = $"{ServiceName}:ID:[ID]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var cacheKey = CACHE_KEY_ID.Replace("[ID]", id);

            var client = httpClientFactory.CreateClient(nameof(VeoveoCdnProvider));
            // the iframe endpoint only serves the content-id shell when the veoveo.io referer is present
            client.DefaultRequestHeaders.Referrer = new Uri("https://veoveo.io/");
            // the kp query param expects the bare numeric id (kp447301 -> 447301)
            var apiId = id.StartsWith(kpPrefix) ? id.Substring(kpPrefix.Length) : id;
            string? baseUri = null;
            if (id.StartsWith(imdbPrefix)) {
                baseUri = imdbBaseUri;
            } else if (id.StartsWith(kpPrefix)) {
                baseUri = kpBaseUri;
            } else {
                logger.LogWarning($"VeoVeoCdnProvider: Unsupported id format: {id}");
                return new MediaStream[0];
            }

            string? contentId;
            if (!cache.TryGetValue(cacheKey, out contentId)) {
                using var iframeResponse = await client.GetAsync(baseUri.Replace("[ID]", apiId), cancellationToken);
                if (!iframeResponse.IsSuccessStatusCode) {
                    // negative cache - avoid hammering the iframe endpoint on repeated failures
                    cache.Set(cacheKey, string.Empty, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                    logger.LogError($"VeoVeoCdnProvider: Failed to get content-id for: {id}. Status code: {iframeResponse.StatusCode}");

                    return new MediaStream[0];
                }

                var html = await iframeResponse.Content.ReadAsStringAsync(cancellationToken);
                var newContentId = Regex.Match(html, "window.MOVIE_ID=(?<id>[0-9]*?);").Groups["id"].Value;
                if (string.IsNullOrWhiteSpace(newContentId)) {
                    cache.Set(cacheKey, string.Empty, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                    logger.LogError($"VeoVeoCdnProvider: Failed to get content-id for: {id}. Status code: {iframeResponse.StatusCode}");

                    return new MediaStream[0];
                }

                cache.Set(cacheKey, newContentId, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Id });
                contentId = newContentId;
            }

            if (string.IsNullOrWhiteSpace(contentId)) {
                return new MediaStream[0];
            }

            using var episodesResponse = await client.GetAsync(apiBaseUri + apiEpisodesUri.Replace("[CNT_ID]", contentId), cancellationToken);
            if (!episodesResponse.IsSuccessStatusCode) {
                logger.LogError($"VeoVeoCdnProvider: Failed to get streams for content-id {contentId}. Status code: {episodesResponse.StatusCode}");

                return new MediaStream[0];
            }

            var episodeJson = await episodesResponse.Content.ReadAsStringAsync(cancellationToken);
            var episodeItems = await JsonSerializerExt.DeserializeAsync<EpisodeItem[]>(episodeJson);
            if (episodeItems == null) {
                logger.LogError($"VeoVeoCdnProvider: Failed to deserialize episodes for content-id {contentId}.");

                return new MediaStream[0];
            }

            EpisodeItem? item = null;
            if (season.HasValue && episode.HasValue) {
                item = episodeItems.FirstOrDefault(x => x.Season?.Order == season && x.Order == episode);
            } else {
                item = episodeItems.FirstOrDefault();
            }

            if (item == null) {
                logger.LogError($"VeoVeoCdnProvider: Failed to get streams for content-id {contentId} - cannot get episode. Status code: {episodesResponse.StatusCode}");

                return new MediaStream[0];
            }

            // movies have a null master path - the files live in the episode variants. a master
            // playlist aggregates every quality, so it is served as a single unknown-quality stream
            var masterUrl = item.m3u8MasterFilePath;
            var variants = item.EpisodeVariants ?? [];
            var useVariants = string.IsNullOrWhiteSpace(masterUrl)
                || (masterUrl.EndsWith(".mp4") && variants.FirstOrDefault()?.Filepath?.EndsWith(".m3u8") == true);

            var episodeTitle = item.Title;
            if (string.IsNullOrWhiteSpace(episodeTitle) && meta != null) {
                episodeTitle = meta.Name;
            }

            var streams = new List<MediaStream>();
            if (useVariants) {
                foreach (var variant in variants) {
                    var filepath = variant.Filepath;
                    if (string.IsNullOrWhiteSpace(filepath)) { continue; }
                    streams.Add(BuildStream(filepath, episodeTitle, variant, ResolveQuality(variant)));
                }

                // several rips of one episode would otherwise share the generic "[VeoVeo]" name and
                // look like duplicates in the stream list - suffix collisions until every name is unique
                var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var stream in streams) {
                    var baseName = stream.Name ?? ServiceName;
                    var name = baseName;
                    for (int n = 2; !usedNames.Add(name); n++) { name = $"{baseName} #{n}"; }
                    stream.Name = name;
                }
            } else {
                // !useVariants implies a non-blank master url
                streams.Add(BuildStream(masterUrl!, episodeTitle, null, 0));
            }

            if (streams.Count == 0) {
                logger.LogError($"VeoVeoCdnProvider: Failed to get stream url for content-id {contentId}.");

                return [];
            }

            return streams.ToArray();
        }

        MediaStream BuildStream(string url, string? episodeTitle, EpisodeVariant? variant, int quality) {
            // when the quality does not resolve, fall back to the variant's rip tag so multiple
            // rips of one episode are not all labelled just "[VeoVeo]"
            var label = quality > 0 ? $"{quality}p" : VariantLabel(variant);
            var stream = new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = string.IsNullOrEmpty(label) ? $"[{ServiceName}]" : $"[{ServiceName}]\n[{label}]",
                Title = episodeTitle,
                Quality = quality,
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            };

            // the variant label (voice-over/quality tag) keeps same-episode streams distinguishable
            if (!string.IsNullOrWhiteSpace(variant?.Title) && !string.IsNullOrWhiteSpace(stream.Title)) {
                stream.Title = $"{stream.Title} [{variant.Title}]";
            }

            return stream;
        }

        // short distinguishing label for a variant whose quality did not resolve: the rip tag taken
        // from the first comma-separated token of the variant title ("DEFAULT" carries no info)
        static string VariantLabel(EpisodeVariant? variant) {
            var title = variant?.Title?.Trim();
            if (string.IsNullOrWhiteSpace(title) || title.Equals("DEFAULT", StringComparison.OrdinalIgnoreCase)) { return ""; }

            var token = title.Split(',')[0].Trim();
            return token.Length is > 0 and <= 32 ? token : "";
        }

        // streamQuality carries rip-source tags (WEB_DL, BDRIP, ...), not pixels; map them to the
        // typical height so the aggregator's hd filter (>640) works. a pixel number in the variant
        // title ("1080p") wins when present.
        static int ResolveQuality(EpisodeVariant variant) {
            var titleMatch = Regex.Match(variant.Title ?? "", "(?<height>[0-9]{3,4})");
            if (titleMatch.Success && int.TryParse(titleMatch.Groups["height"].Value, out var titleHeight) && titleHeight is >= 240 and <= 4320) {
                return titleHeight;
            }

            return (variant.StreamQuality ?? "").ToUpperInvariant() switch {
                "WEB_DL" or "WEBDL" or "BDRIP" or "BLURAY" or "BLU_RAY" => 1080,
                "HDTV" or "HDRIP" or "WEBRIP" or "WEB_RIP" or "WEB" => 720,
                "SATRIP" or "DVDRIP" or "DVD" or "TV" => 576,
                _ => 0
            };
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: veoveo streams are fetched via /stream/proxy, never /stream/play
            throw new NotSupportedException("VeoveoCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }

        #region IProxifiedMediaProvider
        public bool CanHandleUri(string uri) {
            return uri.StartsWith(apiUri);
        }

        public string ToAbsoluteUri(string uri, string relativeUri) {
            if (!CanHandleUri(uri)) {
                logger.LogError($"VeoVeoCdnProvider: Cannot handle uri: {uri}");
                throw new InvalidDataException("Cannot handle uri");
            }

            var newUri = contentBaseUri;
            if (relativeUri.StartsWith("/")) {
                newUri = newUri.TrimEnd('/');
            }
            newUri += relativeUri;

            return newUri;
        }

        // the aggregated master repeats the same audio rendition set once per video quality
        // (audio1080 / audio720 / audio480 with identical track names) - see PlaylistRewriter
        public string? PostProcessPlaylist(string playlist) {
            return PlaylistRewriter.CollapseDuplicateAudioGroups(playlist);
        }
        #endregion

        public class EpisodeItem {
            public int Id { get; set; }
            public string? Title { get; set; }
            public string? OriginalTitle { get; set; }
            public object? Description { get; set; }
            public string? m3u8MasterFilePath { get; set; }
            public int Order { get; set; }
            public SeasonInfo? Season { get; set; }
            public object? WatchedAt { get; set; }
            public object? WatchProgress { get; set; }
            public bool? IsCompleted { get; set; }
            public double? UploadDate { get; set; }
            public List<EpisodeVariant>? EpisodeVariants { get; set; }
        }

        public class SeasonInfo {
            public int Id { get; set; }
            public int Order { get; set; }
        }

        public class EpisodeVariant {
            public int Id { get; set; }
            public int EpisodeId { get; set; }
            public int Duration { get; set; }
            public string? Filepath { get; set; }
            public string? PreviewImageFilepath { get; set; }
            public string? Title { get; set; }
            // rip-source tag ("WEB_DL", "BDRIP", ...), not pixels - see ResolveQuality
            public string? StreamQuality { get; set; }
        }
    }
}
