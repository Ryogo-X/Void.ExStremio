using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Lift.Models;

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
        // feature flag: emit the 1080p dash mpd alongside the hls master. off until the
        // stremio playback 500 is root-caused (2026-12-27); the mpd rewrite path stays in place
        internal static bool EnableDashStreams = false;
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

            var (embed, catalogMiss) = await FetchEmbedAsync(id, cancellationToken);
            if (embed == null) {
                // only a confirmed 404 negative-caches; transient failures (5xx, unparseable
                // page) must retry on the next request, like videohub's empty-catalog handling
                if (catalogMiss) {
                    cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                }
                return [];
            }

            string? masterUrl;
            string? dashUrl;
            string? title;
            string[]? audioNames;
            LiftCc[]? cc;

            if (embed.Movie != null && !season.HasValue) {
                masterUrl = embed.Movie.Hls;
                dashUrl = embed.Movie.Dash;
                title = meta?.Name ?? embed.Movie.Title;
                audioNames = embed.Movie.AudioNames;
                cc = embed.Movie.Cc;
            } else {
                var seasons = embed.Seasons;
                if (seasons == null || seasons.Length == 0) { return []; }

                var selection = SelectEpisode(seasons, season, episode);
                if (selection == null) { return []; }
                var (seasonNumber, episodeItem) = selection.Value;

                masterUrl = episodeItem.Hls;
                dashUrl = episodeItem.Dash;
                title = $"S{seasonNumber} E{episodeItem.Episode}";
                audioNames = episodeItem.AudioNames;
                cc = episodeItem.Cc;
            }

            var streams = new List<MediaStream>();
            if (!string.IsNullOrWhiteSpace(masterUrl)) {
                var quality = await ProbeQualityAsync(masterUrl!, cancellationToken);
                streams.Add(BuildStream(masterUrl!, title, audioNames, cc, quality));
            }
            // the dash mpd carries the 1080p ladder the hls master lacks - emit it too,
            // gated by the feature flag (disabled until the stremio playback 500 is root-caused)
            if (EnableDashStreams && !string.IsNullOrWhiteSpace(dashUrl)) {
                var dashQuality = await ProbeMpdQualityAsync(dashUrl!, cancellationToken);
                streams.Add(BuildStream(dashUrl!, title, audioNames, cc, dashQuality));
            }
            if (streams.Count == 0) { return []; }

            var streamsArray = streams.ToArray();
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        MediaStream BuildStream(string url, string? title, string[]? audioNames, LiftCc[]? cc, int quality) {
            return new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                Title = title,
                // the master carries every voice-over as an audio track - the first name keeps
                // same-title streams distinguishable for the aggregator's dedupe
                Translation = audioNames?.FirstOrDefault(),
                Quality = quality,
                // the master binds its segments to the fetching ip - fetch via the proxy
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url)),
                Subtitles = BuildSubtitles(cc)
            };
        }

        // the embed answers 404 with an error page for unknown titles; zenithjs serves chrome
        // uas only, so the named client carries one, and the referer of the consumer site is
        // required per request. catalogMiss marks a confirmed 404 (negative-cacheable) apart
        // from transient failures
        async Task<(LiftEmbed? Embed, bool CatalogMiss)> FetchEmbedAsync(string id, CancellationToken cancellationToken) {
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
                return (null, response.StatusCode == HttpStatusCode.NotFound);
            }

            var html = await response.Content.ReadAsStringAsync(cancellationToken);
            var embed = await ParseEmbedAsync(html);
            if (embed == null) {
                logger.LogWarning("Lift: embed for {Id} has no sources", id);
            }

            return (embed, false);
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
                return ProbeMasterQuality(master);
            } catch (HttpRequestException) {
                return 0;
            }
        }

        // dash spells quality as Representation height= attributes, not hls RESOLUTION=
        static int ProbeMasterQuality(string master) {
            var height = 0;
            foreach (Match m in Regex.Matches(master, "RESOLUTION=[0-9]+x(?<height>[0-9]+)")) {
                if (int.TryParse(m.Groups["height"].Value, out var h) && h > height) { height = h; }
            }
            return height;
        }

        internal static int ProbeMpdQuality(string mpd) {
            var height = 0;
            // only Representation height= counts - the AdaptationSet maxHeight/maxWidth describe
            // the ceiling of the ladder, not a rendition the client can actually pick
            foreach (Match m in Regex.Matches(mpd, "<Representation[^>]*height=\"(?<h>[0-9]+)\"")) {
                if (int.TryParse(m.Groups["h"].Value, out var h) && h > height) { height = h; }
            }
            return height;
        }

        async Task<int> ProbeMpdQualityAsync(string mpdUrl, CancellationToken cancellationToken) {
            try {
                using var request = new HttpRequestMessage(HttpMethod.Get, mpdUrl);
                request.Headers.TryAddWithoutValidation("Referer", embedReferer);
                using var response = await GetHttpClient().SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode) { return 0; }

                var mpd = await response.Content.ReadAsStringAsync(cancellationToken);
                return ProbeMpdQuality(mpd);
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
                if (movie == null) { return null; }

                // the makePlayer block carries the title next to source: - use it as a
                // fallback when meta has no name
                var title = Regex.Match(html, "title:\\s*\"(?<t>[^\"]+)\"");
                if (title.Success) { movie.Title = title.Groups["t"].Value; }

                return new LiftEmbed() { Movie = movie };
            }

            return null;
        }

        // mirrors videohub's selection: a requested season/episode the embed doesn't carry
        // yields nothing (no cross-season fallback - that would mislabel the stream);
        // without a request the first season's first episode wins (seasons are sorted asc)
        internal static (int SeasonNumber, LiftEpisode Episode)? SelectEpisode(LiftSeason[] seasons, int? season, int? episode) {
            var seasonNumber = season ?? seasons[0].Season;
            var seasonItem = seasons.FirstOrDefault(x => x.Season == seasonNumber);
            if (seasonItem == null) { return null; }

            var episodeItem = episode.HasValue
                ? seasonItem.Episodes?.FirstOrDefault(x => int.TryParse(x.Episode, out var n) && n == episode.Value)
                : seasonItem.Episodes?.FirstOrDefault();

            return episodeItem != null ? (seasonNumber, episodeItem) : null;
        }

        // the seasons array is valid json (quoted keys) - deserialize it, then sort seasons
        // ascending (the live embed lists season 2 before season 1) and episodes within a
        // season by number; episodes without a stream url are dropped and duplicates by
        // episode number collapsed
        static async Task<LiftSeason[]?> ParseSeasonsAsync(string html) {
            var marker = html.IndexOf("seasons:", StringComparison.Ordinal);
            if (marker < 0) { return null; }

            var arr = ExtractBalanced(html, html.IndexOf('[', marker), '[', ']');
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

            var src = ExtractBalanced(html, html.IndexOf('{', start), '{', '}');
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

            var obj = ExtractBalanced(block, block.IndexOf('{', start), '{', '}');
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

            var arr = ExtractBalanced(block, block.IndexOf('[', start), '[', ']');
            if (string.IsNullOrEmpty(arr)) { return null; }

            try {
                return await JsonSerializerExt.DeserializeAsync<LiftCc[]>(arr);
            } catch (JsonException) {
                return null;
            }
        }

        // extracts the balanced {..}/[..] block starting at start, string-literal aware
        // (moved here from the removed lordfilm provider)
        internal static string? ExtractBalanced(string text, int start, char open, char close) {
            if (string.IsNullOrEmpty(text) || start < 0 || start >= text.Length || text[start] != open) { return null; }

            var depth = 0;
            var inString = false;
            var escape = false;

            for (var i = start; i < text.Length; i++) {
                var c = text[i];

                if (inString) {
                    if (escape) { escape = false; }
                    else if (c == '\\') { escape = true; }
                    else if (c == '"') { inString = false; }
                    continue;
                }

                if (c == '"') { inString = true; }
                else if (c == open) { depth++; }
                else if (c == close) {
                    depth--;
                    if (depth == 0) { return text.Substring(start, i - start + 1); }
                }
            }

            return null;
        }

        static string? Clean(string? str) {
            if (string.IsNullOrEmpty(str)) { return null; }

            return str.Replace("\\u0026", "&").Replace("&amp;", "&").Replace("\\/", "/");
        }
        #endregion
    }
}
