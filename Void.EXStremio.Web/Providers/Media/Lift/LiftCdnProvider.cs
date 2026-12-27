using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Lift.Models;
using Void.EXStremio.Web.Providers.Media.LordFilm;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Lift {
    // Lift (lift.com consumer) - keyless embed balancer on zenithjs: the embed page carries
    // either a quoted-key "seasons:" json array (serials) or an unquoted-key "source: {...}"
    // block inside makePlayer({...}) (movies). Streams resolve to *.interkh.com (lordfilm's
    // cdn); the hls master carries every dub as an audio track, so one stream per title is
    // emitted and playback goes through /stream/proxy like lordfilm's. Unknown titles answer
    // 404 with an error page - negative-cached like videohub's empty catalogs.
    class LiftCdnProvider : MediaProviderBase, IMediaProvider, IProxifiedMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string embedBaseUri = "https://api.zenithjs.ws";
        const string embedReferer = "https://lift3.ws/";
        const string consumerHost = "lift.com";

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<LiftCdnProvider> logger;

        public override string ServiceName {
            get { return "Lift"; }
        }

        public LiftCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<LiftCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;

            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
            CACHE_KEY_EMPTY = $"{ServiceName}:EMPTY:[id]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var ckEmpty = CACHE_KEY_EMPTY.Replace("[id]", id);
            if (cache.Get<bool>(ckEmpty)) { return []; }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[se]", seKey);
            var cachedStreams = cache.Get<MediaStream[]>(ckStreams);
            if (cachedStreams != null) { return cachedStreams; }

            var embed = await GetEmbedAsync(id, cancellationToken);
            if (embed == null) {
                // negative cache - the catalog doesn't carry the title; avoid hammering the api
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            LiftEpisode? episodeItem = null;
            string? masterUrl;
            string? title;
            string[]? audioNames;
            LiftCc[]? cc;
            int seasonNumber = 0;

            if (embed.Movie != null && !season.HasValue) {
                masterUrl = embed.Movie.Hls;
                title = meta?.Name;
                audioNames = embed.Movie.AudioNames;
                cc = embed.Movie.Cc;
            } else {
                var seasons = embed.Seasons;
                if (seasons == null || seasons.Length == 0) { return []; }

                // the parser sorts seasons ascending; a serial requested without season gets
                // the first season, without episode its first episode
                seasonNumber = season ?? seasons[0].Season;
                var seasonItem = seasons.FirstOrDefault(x => x.Season == seasonNumber) ?? seasons[0];
                episodeItem = seasonItem.Episodes?.FirstOrDefault(x => episode.HasValue && int.TryParse(x.Episode, out var ep) && ep == episode.Value);
                if (episodeItem == null && !episode.HasValue) {
                    episodeItem = seasonItem.Episodes?.FirstOrDefault();
                }
                if (episodeItem == null) { return []; }

                masterUrl = episodeItem.Hls;
                title = $"S{seasonNumber} E{episodeItem.Episode}";
                audioNames = episodeItem.AudioNames;
                cc = episodeItem.Cc;
            }

            if (string.IsNullOrWhiteSpace(masterUrl)) { return []; }

            var quality = await ProbeQualityAsync(masterUrl!, cancellationToken);

            var stream = new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                Title = title,
                // the master carries every voice-over as an audio track - the first name keeps
                // same-title streams distinguishable for the aggregator's dedupe
                Translation = audioNames?.FirstOrDefault(),
                Quality = quality,
                // the master binds its segments to the fetching ip - fetch via the proxy
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(masterUrl!)),
                Subtitles = BuildSubtitles(cc)
            };

            var streamsArray = new[] { stream };
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        // the embed answers 404 with an error page for unknown titles; zenithjs serves chrome
        // uas only, so the named client carries one, and the referer of the consumer site is
        // required per request
        async Task<LiftEmbed?> GetEmbedAsync(string id, CancellationToken cancellationToken) {
            var path = id.StartsWith(kpPrefix)
                ? $"/embed/kp/{id.Substring(kpPrefix.Length)}"
                : $"/embed/imdb/{Uri.EscapeDataString(id)}";
            var url = $"{embedBaseUri}{path}?host={consumerHost}";

            var client = GetHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Referer", embedReferer);

            using var response = await client.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("Lift: embed for {Id} answered {StatusCode}", id, response.StatusCode);
                return null;
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var embed = await ParseEmbedAsync(html);
            if (embed == null) {
                logger.LogWarning("Lift: embed for {Id} has no sources", id);
            }

            return embed;
        }

        // the hls master is a multi-quality playlist - its highest RESOLUTION is the stream's
        // quality. the master is read through the provider's named client (chrome ua).
        async Task<int> ProbeQualityAsync(string masterUrl, CancellationToken cancellationToken) {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, masterUrl);
                request.Headers.TryAddWithoutValidation("Referer", embedReferer);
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

        Subtitles[]? BuildSubtitles(LiftCc[]? cc) {
            if (cc == null || cc.Length == 0) { return null; }

            return cc
                .Where(x => !string.IsNullOrWhiteSpace(x.Url))
                .Select(x => new Subtitles() {
                    Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Url!)),
                    Lang = ResolveSubtitleLang(x.Name)
                })
                .ToArray();
        }

        // the cc names are free-form ("Eng. full - 2", "Укр. повні - 3") - map to iso 639
        // (same mapping as lordfilm's)
        static string? ResolveSubtitleLang(string? name) {
            if (string.IsNullOrEmpty(name)) { return null; }
            if (name.Contains("eng", StringComparison.OrdinalIgnoreCase)) { return "en"; }
            if (name.Contains("укр", StringComparison.OrdinalIgnoreCase) || name.Contains("ukr", StringComparison.OrdinalIgnoreCase)) { return "uk"; }
            if (name.Contains("рус", StringComparison.OrdinalIgnoreCase)) { return "ru"; }

            return null;
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: lift streams go through /stream/proxy
            throw new NotSupportedException("LiftCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }

        #region IProxifiedMediaProvider
        // the interkh cdn hosts rotate (hye1eaipby4w / fzbvbmcbajbbbb / ...) - match the zone
        public bool CanHandleUri(string uri) {
            return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
                && parsed.Host.EndsWith(".interkh.com", StringComparison.OrdinalIgnoreCase);
        }

        public string ToAbsoluteUri(string baseUri, string relativeUri) {
            return new Uri(new Uri(baseUri), relativeUri).ToString();
        }

        // the master repeats every audio rendition once per mirror group (audio0 /
        // failover-audio-0) and repeats each variant per mirror - collapse to the first
        // group and the first variant per resolution so players don't flatten duplicates
        public string? PostProcessPlaylist(string playlist) {
            return PlaylistRewriter.CollapseDuplicateAudioGroups(playlist);
        }
        #endregion

        #region Embed parsing
        internal static async Task<LiftEmbed?> ParseEmbedAsync(string html) {
            if (string.IsNullOrEmpty(html)) { return null; }

            if (html.Contains("seasons:", StringComparison.Ordinal)) {
                var seasons = await ParseSeasonsAsync(html);
                if (seasons != null && seasons.Length > 0) {
                    return new LiftEmbed() { Seasons = seasons };
                }

                return null;
            }

            if (html.Contains("source:", StringComparison.Ordinal)) {
                var movie = await ParseSourceAsync(html);
                return movie != null ? new LiftEmbed() { Movie = movie } : null;
            }

            return null;
        }

        // the seasons array is valid json (quoted keys) - deserialize it, then sort seasons
        // ascending (the live embed lists season 2 before season 1) and episodes within a
        // season by number; episodes without a stream url are dropped and duplicates by
        // episode number collapsed
        static async Task<LiftSeason[]?> ParseSeasonsAsync(string html) {
            var marker = html.IndexOf("seasons:", StringComparison.Ordinal);
            if (marker < 0) { return null; }

            var arr = LordFilmCdnProvider.ExtractBalanced(html, html.IndexOf('[', marker), '[', ']');
            if (string.IsNullOrEmpty(arr)) { return null; }

            LiftSeason[]? root;
            try {
                root = await JsonSerializerExt.DeserializeAsync<LiftSeason[]>(arr);
            } catch (JsonException) {
                return null;
            }

            if (root == null || root.Length == 0) { return null; }

            var seasons = new List<LiftSeason>();
            foreach (var group in root.Where(s => s != null && s.Season > 0).OrderBy(s => s.Season)) {
                var episodes = new List<LiftEpisode>();
                var unique = new HashSet<string>();

                foreach (var ep in group.Episodes ?? []) {
                    if (ep == null || string.IsNullOrWhiteSpace(ep.Episode)) { continue; }
                    if (!unique.Add(ep.Episode.Trim())) { continue; }
                    if (string.IsNullOrWhiteSpace(ep.Hls) && string.IsNullOrWhiteSpace(ep.Dash)) { continue; }

                    episodes.Add(ep);
                }

                if (episodes.Count == 0) { continue; }

                episodes.Sort((a, b) => EpisodeNumber(a.Episode).CompareTo(EpisodeNumber(b.Episode)));

                seasons.Add(new LiftSeason() { Season = group.Season, Episodes = episodes.ToArray() });
            }

            return seasons.Count > 0 ? seasons.ToArray() : null;
        }

        static int EpisodeNumber(string? episode) {
            return int.TryParse(Regex.Match(episode ?? string.Empty, "[0-9]+").Value, out var n) ? n : 0;
        }

        // the movie source block has unquoted keys (hls: "...", audio: {...}, cc: [...]) -
        // regex the urls, deserialize the nested json blocks
        static async Task<LiftMovie?> ParseSourceAsync(string html) {
            var start = html.IndexOf("source:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var src = LordFilmCdnProvider.ExtractBalanced(html, html.IndexOf('{', start), '{', '}');
            if (string.IsNullOrEmpty(src)) { return null; }

            var hls = MatchUrl(src, "hls");
            var dash = MatchUrl(src, "dasha") ?? MatchUrl(src, "dash");

            if (string.IsNullOrEmpty(hls) && string.IsNullOrEmpty(dash)) { return null; }

            return new LiftMovie() {
                Hls = hls,
                Dash = dash,
                Audio = await ParseAudioAsync(src),
                Cc = await ParseCcAsync(src)
            };
        }

        static string? MatchUrl(string block, string key) {
            var m = Regex.Match(block, key + ":\\s*\"(https?://[^\"]+)\"", RegexOptions.IgnoreCase);
            return m.Success ? Clean(m.Groups[1].Value) : null;
        }

        static async Task<LiftAudio?> ParseAudioAsync(string block) {
            var start = block.IndexOf("audio:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var obj = LordFilmCdnProvider.ExtractBalanced(block, block.IndexOf('{', start), '{', '}');
            if (string.IsNullOrEmpty(obj)) { return null; }

            try {
                return await JsonSerializerExt.DeserializeAsync<LiftAudio>(obj);
            } catch (JsonException) {
                return null;
            }
        }

        static async Task<LiftCc[]?> ParseCcAsync(string block) {
            var start = block.IndexOf("cc:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var arr = LordFilmCdnProvider.ExtractBalanced(block, block.IndexOf('[', start), '[', ']');
            if (string.IsNullOrEmpty(arr)) { return null; }

            try {
                return await JsonSerializerExt.DeserializeAsync<LiftCc[]>(arr);
            } catch (JsonException) {
                return null;
            }
        }

        static string? Clean(string? str) {
            if (string.IsNullOrEmpty(str)) { return null; }

            return str.Replace("\\u0026", "&").Replace("&amp;", "&").Replace("\\/", "/");
        }
        #endregion
    }
}
