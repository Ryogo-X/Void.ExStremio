using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Cdp;
using Void.EXStremio.Web.Providers.Media.Zetflix.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Zetflix {
    // Zetflix (zet-flix.online) - ru videobalanser ("Мульти-CDN: obrut.show -> superdupercdn"),
    // keyed by kinopoisk id only. The player page ({host}/iplayer/player.php?id={base64 of the
    // videodb.php source}) embeds the obrut.show player as an iframe; the obrut embed carries the
    // stream tree as a base64 payload inside new Player("...") (decoy runs stripped, then the
    // balanced json root: movies [{title,file}], serials [{title,folder:[{title,folder:[...]]}]}).
    // The obrut zone sits behind the DDoS-Guard "invisible" wall - the wsdk.js fingerprint ->
    // /include/collect -> wd_approval cookie cycle only completes in a real browser, so the embed
    // is read through the shared headless edge (SharedCdpBrowser - its persistent profile keeps
    // the wall cookie alive across requests). Fallback on the same host: the packed
    // videodb.php?kp= page, which yields its Playerjs file:[...] config once executed in the
    // browser too. The stream urls are quality-tagged ([1080p]url,[720p]...) and go through
    // /stream/proxy like the other balancers'.
    class ZetflixCdnProvider : MediaProviderBase, IMediaProvider {
        const string kpPrefix = "kp";

        // the go host is the live entry; the apr hosts it rotates to (7apr...) are nxdomain
        const string goHost = "https://go.zet-flix.online";
        const string playerUriTemplate = goHost + "/iplayer/player.php?id=[id]";
        const string videodbUriTemplate = goHost + "/iplayer/videodb.php?kp=[kp][season]";

        // decoy runs interleaved in the obrut player payload (// + base64 of 3-char junk)
        static readonly string[] PayloadDecoys = [
            "//dC90L3Q=", "//Yi9iL2I=", "//dS91L3U=", "//ci9yL3I=", "//by9vL28="
        ];

        readonly string CACHE_KEY_STREAMS;

        readonly ILogger<ZetflixCdnProvider> logger;
        readonly SharedCdpBrowser cdpBrowser;

        public override string ServiceName {
            get { return "Zetflix"; }
        }

        public ZetflixCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, SharedCdpBrowser cdpBrowser, ILogger<ZetflixCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
            this.cdpBrowser = cdpBrowser;

            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
        }

        // the api is kp-keyed; the aggregator resolves tt -> kp and adds it to the id list
        public bool CanGetStreams(string id) {
            return id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var kpId = id.Substring(kpPrefix.Length);
            var seasonNumber = season ?? 1;

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[se]", seKey);
            var cachedStreams = cache.Get<MediaStream[]>(ckStreams);
            if (cachedStreams != null) { return cachedStreams; }

            // the player page source is carried base64-encoded in the id param
            var source = $"/iplayer/videodb.php?kp={kpId}" + (season.HasValue ? $"&season={season.Value}" : "");
            var playerId = Convert.ToBase64String(Encoding.UTF8.GetBytes(source));
            var pageUrl = playerUriTemplate.Replace("[id]", playerId);

            // the player page itself is wall-free - the iframe src is read with a plain fetch
            string? iframeSrc = null;
            {
                var client = GetHttpClient();
                using var request = new HttpRequestMessage(HttpMethod.Get, pageUrl);
                request.Headers.Referrer = new Uri(goHost + "/");
                request.Headers.TryAddWithoutValidation("origin", goHost);

                using var response = await client.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode) {
                    var pageHtml = await response.Content.ReadAsStringAsync(cancellationToken);
                    iframeSrc = Regex.Match(pageHtml, "<iframe[^>]*?\\ssrc=\"([^\"]+)\"", RegexOptions.IgnoreCase).Groups[1].Value;
                } else {
                    logger.LogWarning("Zetflix: player page for {Id} answered {StatusCode}", id, (int)response.StatusCode);
                }
            }

            var obrutUrl = ResolveUrl(iframeSrc, goHost);

            // both stream sources need js execution (the obrut wall / the packed videodb page),
            // so one browser tab serves both attempts
            MediaStream[]? streams = null;
            await using var cdp = await cdpBrowser.AcquirePageAsync(cancellationToken);
            if (cdp == null) {
                logger.LogWarning("Zetflix: no edge/chromium found - the obrut wall and the packed videodb page both need a browser");
                return [];
            }

            // 1. the obrut embed - the wall's cookie flow completes in-browser
            if (!string.IsNullOrWhiteSpace(obrutUrl)) {
                streams = await GetObrutStreamsAsync(cdp, obrutUrl, pageUrl, seasonNumber, episode, meta, cancellationToken);
            }

            // 2. the videodb.php fallback on the same host
            if (streams == null || streams.Length == 0) {
                streams = await GetVideodbStreamsAsync(cdp, kpId, season, episode, meta, cancellationToken);
            }

            if (streams == null || streams.Length == 0) {
                // negative cache - avoid launching a browser on every repeated miss
                cache.Set<MediaStream[]>(ckStreams, [], new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                logger.LogWarning("Zetflix: no streams for {Id} (obrut: {ObrutUrl})", id, obrutUrl);
                return [];
            }

            cache.Set(ckStreams, streams, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streams;
        }

        static string? ResolveUrl(string? src, string baseUrl) {
            if (string.IsNullOrWhiteSpace(src)) { return null; }

            return src.StartsWith("//", StringComparison.Ordinal) ? "https:" + src
                : src.StartsWith("/", StringComparison.Ordinal) ? baseUrl + src
                : src;
        }

        #region obrut embed
        async Task<MediaStream[]?> GetObrutStreamsAsync(CdpPage cdp, string obrutUrl, string pageUrl, int seasonNumber, int? episode, ExtendedMeta? meta, CancellationToken cancellationToken) {
            await cdp.NavigateAsync(obrutUrl, pageUrl, cancellationToken);

            // the wall serves the challenge shell first; the real embed (new Player(...)) lands
            // once the wd_approval cookie is set. the "cookie not saved" page offers a retry.
            var html = await cdp.WaitForHtmlAsync(h => h.Contains("new Player("), TimeSpan.FromSeconds(45), cancellationToken);
            if (html == null) {
                await cdp.EvaluateAsync("document.getElementById('wd-retry')?.click()");
                html = await cdp.WaitForHtmlAsync(h => h.Contains("new Player("), TimeSpan.FromSeconds(20), cancellationToken);
            }
            if (html == null) {
                logger.LogWarning("Zetflix: the obrut wall never lifted for {ObrutUrl}", obrutUrl);
                return null;
            }

            var playerData = Regex.Match(html, "new\\s+Player\\(\"([^\"]+)\"\\)", RegexOptions.IgnoreCase).Groups[1].Value;
            var decoded = DecodeObrutPayload(playerData);
            if (string.IsNullOrWhiteSpace(decoded)) {
                logger.LogWarning("Zetflix: the obrut player payload did not decode");
                return null;
            }

            // the payload is the json root; when it isn't valid json the quality list is read
            // straight out of the decoded text (the lampac fallback)
            if (TryExtractBalanced(decoded, out var json)) {
                try {
                    using var doc = JsonDocument.Parse(json);
                    var streams = BuildObrutStreams(doc.RootElement, seasonNumber, episode, meta);
                    if (streams.Count > 0) { return streams.ToArray(); }
                } catch (JsonException) {
                    // fall through to the raw quality-list read
                }
            }

            var rawStreams = BuildFromQualityString(decoded, seasonNumber, episode, meta);
            return rawStreams.Count > 0 ? rawStreams.ToArray() : null;
        }

        // the payload starts at the first "eyJ" (base64 of '{); decoy runs are stripped, the
        // remainder padded and decoded. utf8 first (the json carries cyrillic titles), latin1
        // as the fallback the lampac module uses.
        internal static string? DecodeObrutPayload(string playerData) {
            if (string.IsNullOrWhiteSpace(playerData)) { return null; }

            var payloadIndex = playerData.IndexOf("eyJ", StringComparison.Ordinal);
            if (payloadIndex < 0) { return null; }

            try {
                var payload = playerData.Substring(payloadIndex);
                foreach (var decoy in PayloadDecoys) {
                    payload = payload.Replace(decoy, string.Empty);
                }

                var padding = (4 - payload.Length % 4) % 4;
                var bytes = Convert.FromBase64String(payload.PadRight(payload.Length + padding, '='));

                var utf8 = Encoding.UTF8.GetString(bytes);
                // replacement chars mean the bytes weren't utf8 - latin1 round-trips them
                return utf8.Contains('\uFFFD') ? Encoding.Latin1.GetString(bytes) : utf8;
            } catch (FormatException) {
                return null;
            }
        }

        // extracts the first balanced {..} block, string-literal aware
        internal static bool TryExtractBalanced(string text, out string json) {
            json = string.Empty;
            if (string.IsNullOrEmpty(text)) { return false; }

            var start = text.IndexOf('{');
            if (start < 0) { return false; }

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
                else if (c == '{') { depth++; }
                else if (c == '}') {
                    depth--;
                    if (depth == 0) {
                        json = text.Substring(start, i - start + 1);
                        return true;
                    }
                }
            }

            return false;
        }

        // the obrut root: file is the season tree (serials), the voice list (movies) or a single
        // file string. seasons/episodes are matched by the number in their titles.
        internal static List<MediaStream> BuildObrutStreams(JsonElement root, int seasonNumber, int? episode, ExtendedMeta? meta) {
            var streams = new List<MediaStream>();
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("file", out var file)) { return streams; }

            if (file.ValueKind == JsonValueKind.String) {
                // single file, no voice split
                AddQualityStreams(streams, file.GetString()!, null, seasonNumber, episode, meta);
                return streams;
            }
            if (file.ValueKind != JsonValueKind.Array) { return streams; }

            var items = file.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToList();
            if (items.Count == 0) { return streams; }

            if (items[0].TryGetProperty("folder", out _)) {
                // serial: seasons -> episodes -> voices
                var seasonItem = FindByNumber(items, seasonNumber) ?? (items.Count == 1 && seasonNumber == 1 ? items[0] : (JsonElement?)null) ?? items[0];
                if (!seasonItem.TryGetProperty("folder", out var episodes) || episodes.ValueKind != JsonValueKind.Array) { return streams; }

                var episodeItems = episodes.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToList();
                if (episodeItems.Count == 0) { return streams; }

                var episodeItem = (episode.HasValue ? FindByNumber(episodeItems, episode.Value) : null) ?? episodeItems[0];

                if (episodeItem.TryGetProperty("folder", out var voices) && voices.ValueKind == JsonValueKind.Array) {
                    foreach (var voice in voices.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object)) {
                        var voiceFile = voice.TryGetProperty("file", out var vf) ? vf.GetString() : null;
                        if (string.IsNullOrWhiteSpace(voiceFile)) { continue; }
                        AddQualityStreams(streams, voiceFile!, voice.TryGetProperty("title", out var vt) ? vt.GetString() : null, seasonNumber, episode, meta);
                    }
                } else if (episodeItem.TryGetProperty("file", out var ef)) {
                    AddQualityStreams(streams, ef.GetString() ?? string.Empty, null, seasonNumber, episode, meta);
                }
            } else {
                // movie: the root items are the voices
                foreach (var item in items) {
                    var itemFile = item.TryGetProperty("file", out var f) ? f.GetString() : null;
                    if (string.IsNullOrWhiteSpace(itemFile)) { continue; }
                    AddQualityStreams(streams, itemFile!, item.TryGetProperty("title", out var t) ? t.GetString() : null, seasonNumber, episode, meta);
                }
            }

            return streams;
        }

        // the first item whose title carries the requested number
        static JsonElement? FindByNumber(List<JsonElement> items, int number) {
            foreach (var item in items) {
                if (!item.TryGetProperty("title", out var title)) { continue; }
                var match = Regex.Match(title.GetString() ?? string.Empty, "[0-9]+");
                if (match.Success && int.Parse(match.Value) == number) { return item; }
            }
            return null;
        }
        #endregion

        #region videodb.php fallback
        async Task<MediaStream[]?> GetVideodbStreamsAsync(CdpPage cdp, string kpId, int? season, int? episode, ExtendedMeta? meta, CancellationToken cancellationToken) {
            var videodbUrl = videodbUriTemplate
                .Replace("[kp]", kpId)
                .Replace("[season]", season.HasValue ? $"&season={season.Value}" : "");

            // the packed page only yields its config once executed - referer google like lampac
            await cdp.NavigateAsync(videodbUrl, "https://www.google.com/", cancellationToken);
            var html = await cdp.WaitForHtmlAsync(h => h.Contains("new Playerjs"), TimeSpan.FromSeconds(20), cancellationToken);
            if (html == null) {
                logger.LogWarning("Zetflix: the videodb.php page never rendered for kp{KpId}", kpId);
                return null;
            }

            var embed = ParsePlayerjsEmbed(html);
            if (embed?.Pl == null || embed.Pl.Length == 0) { return null; }

            var streams = new List<MediaStream>();
            if (embed.Movie) {
                // movies: one entry per voice
                foreach (var voice in embed.Pl) {
                    if (string.IsNullOrWhiteSpace(voice.File)) { continue; }
                    AddQualityStreams(streams, voice.File!, voice.Title, season ?? 1, null, meta);
                }
            } else {
                // serials: one entry per voice, each carrying the episode list
                foreach (var voice in embed.Pl) {
                    var episodeItem = PickEpisode(voice.Folder, episode);
                    if (episodeItem == null || string.IsNullOrWhiteSpace(episodeItem.File)) { continue; }
                    AddQualityStreams(streams, episodeItem.File!, voice.Title, season ?? 1, episode, meta);
                }
            }

            return streams.Count > 0 ? streams.ToArray() : null;
        }

        // the playerjs config: file:[{title: "...", file: "..."}] - a js array literal with
        // unquoted keys, normalized to json. movies carry the file directly, serials a folder of
        // episodes (the "comment" field tells them apart).
        internal static ZetflixPlayerjsEmbed? ParsePlayerjsEmbed(string html) {
            if (string.IsNullOrEmpty(html)) { return null; }

            var file = Regex.Match(html, "file:(\\[[^\\n]+\\])(,|}\\) ;)", RegexOptions.None).Groups[1].Value;
            if (string.IsNullOrWhiteSpace(file)) {
                file = Regex.Match(html, "file:(\\[[\\s\\S]+?\\])\\s*(,|}\\) ;)", RegexOptions.Multiline).Groups[1].Value;
            }
            if (string.IsNullOrWhiteSpace(file)) { return null; }

            file = Regex.Replace(file.Trim(), "(\\{|, )([a-zA-Z_][a-zA-Z0-9_]*): ?", "$1\"$2\":")
                .Replace("},]", "}]");

            try {
                var pl = JsonSerializer.Deserialize<ZetflixPlayerjsVoice[]>(file, new JsonSerializerOptions() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
                if (pl == null || pl.Length == 0) { return null; }

                return new ZetflixPlayerjsEmbed() {
                    Pl = pl,
                    Movie = !file.Contains("\"comment\"", StringComparison.OrdinalIgnoreCase)
                };
            } catch (JsonException) {
                return null;
            }
        }
        #endregion

        #region streams
        // "[360p]url,[480p]url,..." - the urls may carry json-escaped slashes (the obrut payload
        // is regexed before json parsing). [auto]/[авто] and a bare first url count as 1080p.
        internal static List<MediaStream> AddQualityStreams(List<MediaStream> streams, string file, string? voice, int seasonNumber, int? episode, ExtendedMeta? meta) {
            if (string.IsNullOrWhiteSpace(file)) { return streams; }

            var matches = Regex.Matches(file.Replace("\\/", "/"), "\\[(?<quality>[0-9]+)p?\\](?<url>https?://[^\\[\\|,\\s\"]+)");
            if (matches.Count == 0) {
                // no quality tags - the auto entry or the first url, both as unknown quality
                var auto = Regex.Match(file, "\\[(?:auto|авто)\\](https?://[^\\[\\|,\\s\"]+)", RegexOptions.IgnoreCase);
                if (auto.Success) {
                    streams.Add(BuildStream(auto.Groups[1].Value, voice, seasonNumber, episode, meta, 0));
                    return streams;
                }
                var first = Regex.Match(file, "(https?://[^\\[\\|,\\s\"]+)");
                if (first.Success) {
                    streams.Add(BuildStream(first.Groups[1].Value, voice, seasonNumber, episode, meta, 0));
                }
                return streams;
            }

            foreach (Match m in matches) {
                streams.Add(BuildStream(m.Groups["url"].Value, voice, seasonNumber, episode, meta, int.Parse(m.Groups["quality"].Value)));
            }
            return streams;
        }

        // the decoded obrut payload that isn't valid json - the quality list sits in the text
        internal static List<MediaStream> BuildFromQualityString(string decoded, int seasonNumber, int? episode, ExtendedMeta? meta) {
            var streams = new List<MediaStream>();
            AddQualityStreams(streams, decoded, null, seasonNumber, episode, meta);
            return streams;
        }

        static int? ExtractNumber(string? text) {
            if (string.IsNullOrWhiteSpace(text)) { return null; }
            var match = Regex.Match(text, "[0-9]+");
            return match.Success ? int.Parse(match.Value) : null;
        }

        // the episode whose comment carries the requested number; the first one when the
        // number isn't in the tree (or no episode was requested)
        internal static Models.ZetflixPlayerjsEpisode? PickEpisode(Models.ZetflixPlayerjsEpisode[]? folder, int? episode) {
            if (folder == null || folder.Length == 0) { return null; }
            return episode.HasValue
                ? folder.FirstOrDefault(x => ExtractNumber(x.Comment) == episode.Value) ?? folder[0]
                : folder[0];
        }

        static MediaStream BuildStream(string url, string? voice, int seasonNumber, int? episode, ExtendedMeta? meta, int quality) {
            // the voice keeps same-title streams distinguishable - the aggregator dedupes on
            // name+title, so it travels in the title like videohub's
            var title = episode.HasValue || seasonNumber > 1
                ? $"S{seasonNumber}" + (episode.HasValue ? $" E{episode.Value}" : "")
                : meta?.Name;

            var streamTitle = string.IsNullOrWhiteSpace(voice)
                ? title
                : string.IsNullOrWhiteSpace(title) ? voice : $"{title} [{voice}]";

            return new MediaStream() {
                ProviderName = "Zetflix",
                CdnName = "zetflix",
                Name = quality > 0 ? "[Zetflix]\n[" + quality + "p]" : "[Zetflix]",
                Title = streamTitle,
                Translation = voice,
                Quality = quality,
                // the cdn hosts rotate and some zones are geo-walled - fetch via the proxy
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            };
        }

        // kinopoisk id -> the obrut embed path segment: base64 of the decimal id, '=' trimmed,
        // reversed (447301 -> xAzM3QDN)
        internal static string EncodeKp(long kinopoiskId) {
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(kinopoiskId.ToString()));
            var trimmed = encoded.TrimEnd('=');
            return new string(trimmed.Reverse().ToArray());
        }
        #endregion

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: zetflix streams go through /stream/proxy
            throw new NotSupportedException("ZetflixCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }
    }
}