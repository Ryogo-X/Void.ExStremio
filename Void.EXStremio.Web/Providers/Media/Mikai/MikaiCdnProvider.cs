using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Mikai.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Mikai {
    // Mikai (api.mikai.me) - anime-only catalog with native imdb search and per-voice-over
    // releases; each episode's sources point at embed backends (ashdi preferred - inline hls
    // master, 1080/720/480 ladder). The ashdi master 403s without its origin referer, so the
    // streams go through /stream/play with the provider's own GetMedia.
    class MikaiCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";

        const string apiBaseUri = "https://api.mikai.me/public/v1";
        const string ashdiOrigin = "https://ashdi.vip";

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<MikaiCdnProvider> logger;

        public override string ServiceName {
            get { return "Mikai"; }
        }

        public MikaiCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<MikaiCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
            CACHE_KEY_EMPTY = $"{ServiceName}:EMPTY:[id]";
        }

        public bool CanGetStreams(string id) {
            // the catalog is anime-only and its search indexes imdb ids exactly; kp ids arrive
            // via the aggregator's imdb resolution
            return id.StartsWith(imdbPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return link.SourceUri.Host.EndsWith("ashdi.vip", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var ckEmpty = CACHE_KEY_EMPTY.Replace("[id]", id);
            if (cache.Get<bool>(ckEmpty)) { return []; }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS.Replace("[id]", id).Replace("[se]", seKey);
            var cached = cache.Get<MediaStream[]>(ckStreams);
            if (cached != null) { return cached; }

            var anime = await FindAnimeAsync(id, cancellationToken);
            if (anime == null) {
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            var releases = await FetchReleasesAsync(anime.Ids!.Mikai, cancellationToken);
            if (releases == null || releases.Length == 0) { return []; }

            var streams = new List<MediaStream>();
            foreach (var release in releases) {
                if (release.Episodes == null || release.Episodes.Length == 0) { continue; }

                // an explicit episode picks that episode; a movie (single episode) takes the first
                var episodeItem = episode.HasValue
                    ? release.Episodes.FirstOrDefault(x => x.Number == episode.Value)
                    : release.Episodes.FirstOrDefault();
                if (episodeItem == null) { continue; }

                var embedUrl = episodeItem.Sources?.FirstOrDefault(x => x.Provider == "ashdi")?.EmbedUrl
                    ?? episodeItem.Sources?.FirstOrDefault()?.EmbedUrl;
                if (string.IsNullOrWhiteSpace(embedUrl)) { continue; }

                var masterUrl = await ResolveAshdiMasterAsync(embedUrl!, cancellationToken);
                if (string.IsNullOrWhiteSpace(masterUrl)) { continue; }

                var quality = await ProbeQualityAsync(masterUrl!, cancellationToken);
                var team = release.Teams?.FirstOrDefault()?.Name;
                streams.Add(new MediaStream() {
                    ProviderName = ServiceName,
                    CdnName = ServiceName.ToLowerInvariant(),
                    Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                    // the voice-over team keeps same-quality streams distinguishable
                    Title = string.IsNullOrWhiteSpace(team) ? meta?.Name : team,
                    Translation = team,
                    Quality = quality,
                    Url = $"/stream/play/{Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(masterUrl)))}?source={ServiceName}&format={MediaFormatType.HLS}&quality={quality}"
                });
            }

            if (streams.Count == 0) { return []; }

            var streamsArray = streams.ToArray();
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        // the search indexes imdb ids exactly - keep only the hit whose ids.imdb matches
        async Task<MikaiAnime?> FindAnimeAsync(string id, CancellationToken cancellationToken) {
            try {
                var url = $"{apiBaseUri}/anime?search={Uri.EscapeDataString(id)}";
                var json = await GetHttpClient().GetStringAsync(url, cancellationToken);
                var search = JsonSerializer.Deserialize<MikaiSearch>(json, JsonSerializerOptions.Web);
                return search?.Result?.FirstOrDefault(x => x.Ids?.Imdb == id);
            } catch (HttpRequestException) {
                return null;
            } catch (JsonException) {
                return null;
            }
        }

        async Task<MikaiRelease[]?> FetchReleasesAsync(int mikaiId, CancellationToken cancellationToken) {
            try {
                var json = await GetHttpClient().GetStringAsync($"{apiBaseUri}/anime/{mikaiId}/player", cancellationToken);
                var player = JsonSerializer.Deserialize<MikaiPlayer>(json, JsonSerializerOptions.Web);
                return player?.Result?.Releases;
            } catch (HttpRequestException) {
                return null;
            } catch (JsonException) {
                return null;
            }
        }

        // the ashdi embed page carries the inline master url in its player config
        async Task<string?> ResolveAshdiMasterAsync(string embedUrl, CancellationToken cancellationToken) {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, embedUrl);
                request.Headers.TryAddWithoutValidation("Referer", ashdiOrigin + "/");
                using var response = await GetHttpClient().SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode) { return null; }

                var html = await response.Content.ReadAsStringAsync(cancellationToken);
                var match = Regex.Match(html, "https://ashdi\\.vip/[^\"'\\s]+\\.m3u8[^\"'\\s]*");
                return match.Success ? match.Value : null;
            } catch (HttpRequestException) {
                return null;
            }
        }

        async Task<int> ProbeQualityAsync(string masterUrl, CancellationToken cancellationToken) {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, masterUrl);
                request.Headers.TryAddWithoutValidation("Referer", ashdiOrigin + "/");
                using var response = await GetHttpClient().SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode) { return 0; }

                var master = await response.Content.ReadAsStringAsync(cancellationToken);
                var height = 0;
                foreach (Match m in Regex.Matches(master, "RESOLUTION=[0-9]+x(?<height>[0-9]+)")) {
                    if (int.TryParse(m.Groups["height"].Value, out var h) && h > height) { height = h; }
                }
                return height;
            } catch (HttpRequestException) {
                return 0;
            }
        }

        public async Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            var uri = link.SourceUri.ToString();
            var client = GetHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Referer", ashdiOrigin + "/");
            if (range != null) {
                request.Headers.Range = range;
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var isPlaylist = uri.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentType?.MediaType?.Contains("mpegurl") == true;

            if (isPlaylist) {
                var playlist = await response.Content.ReadAsStringAsync(cancellationToken);
                playlist = Regex.Replace(playlist, "(?<uri>(https?://[^\\s\"\n]+|[^\\s\"\n]+\\.m3u8|[^\\s\"\n]+\\.ts))", m => {
                    var raw = m.Groups["uri"].Value.Trim();
                    if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("#")) { return raw; }
                    var absolute = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? raw
                        : new Uri(new Uri(uri), raw).ToString();
                    var encoded = Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(absolute)));
                    return $"/stream/play/{encoded}?source={ServiceName}&format={MediaFormatType.HLS}&quality=0";
                });
                return new PlaylistMediaSource("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(playlist));
            }

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new StreamMediaSource(
                response.Content.Headers.ContentType?.MediaType ?? "video/mp4",
                stream,
                response.Content.Headers.ContentLength) {
                AcceptRanges = response.Headers.AcceptRanges.ToString(),
                ContentRange = response.Content.Headers.ContentRange?.ToString()
            };
        }
    }
}