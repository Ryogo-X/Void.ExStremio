using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Lift.Models;
using Void.EXStremio.Web.Providers.Media.LordFilm;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Lift {
    // Lift (lift.com consumer) - keyless embed balancer on zenithjs: the embed page carries
    // either a quoted-key "seasons:" json array (serials) or an unquoted-key "source: {...}"
    // block inside makePlayer({...}) (movies). Streams resolve to *.interkh.com (lordfilm's
    // cdn); the hls master carries every dub as an audio track, so one stream per title is
    // emitted and playback goes through /stream/proxy like lordfilm's.
    class LiftCdnProvider : MediaProviderBase {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        public override string ServiceName {
            get { return "Lift"; }
        }

        public LiftCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<LiftCdnProvider> logger) : base(httpClientFactory, cache) {
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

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
