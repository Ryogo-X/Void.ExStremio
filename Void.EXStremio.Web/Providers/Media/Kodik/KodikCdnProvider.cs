using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Kodik.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Kodik {
    // Kodik (kodikplayer.com / solodcdn) - ru anime/video host with an id-based api.
    // Search by imdb/kp id returns one entry per dub, each with a player embed link;
    // with_episodes=true adds the material's seasons and per-episode embed links,
    // which is what tells the separate per-season materials of one title apart.
    // The embed page carries the urlParams signing json, the vInfo type/hash/id and the
    // player script; the script's atob(...) reveals the /ftor endpoint, whose answer's
    // link srcs are caesar-shifted + base64-encoded solodcdn urls. The cdn serves
    // without a referer. Solodcdn hands out one muxed media playlist per dub, so the
    // provider wraps it in a master that declares the dub studio as a named audio
    // rendition - players would otherwise label the probed track with the bare language.
    // The api token is public (shipped in every embed); KODIK_API_KEY overrides it.
    class KodikCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string searchUri = "https://kodik-api.com/search";
        const string playerBaseUri = "https://kodikplayer.com";

        // token from the public embeds (private/inventory.md); env var overrides
        internal const string defaultApiKey = "56a768d08f43091901c44b54fe970049";

        // voice dubs are preferred over subtitle tracks; at most this many dubs are served
        const int MaxDubs = 3;

        readonly string apiKey;
        readonly string CACHE_KEY_SEARCH;
        readonly string CACHE_KEY_STREAMS;

        // the winning caesar shift is stable per cdn revision - probing 0..25 on every
        // link is wasted work once one has hit
        int caesarShift = -1;

        readonly ILogger<KodikCdnProvider> logger;

        public override string ServiceName {
            get { return "Kodik"; }
        }

        public KodikCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<KodikCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
            apiKey = Environment.GetEnvironmentVariable("KODIK_API_KEY") ?? defaultApiKey;

            CACHE_KEY_SEARCH = $"{ServiceName}:SEARCH:[id]";
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return link.SourceType == ServiceName.ToLowerInvariant();
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[se]", seKey);
            var cachedStreams = cache.Get<MediaStream[]>(ckStreams);
            if (cachedStreams != null) { return cachedStreams; }

            var materials = await SearchAsync(id, cancellationToken);
            if (materials == null || materials.Length == 0) { return []; }

            // one entry per dub, voice translations first, in api order otherwise.
            // kodik serves serials as separate per-season materials in no particular
            // season order (s2 can come before s1), so a season request must prefer
            // the materials that actually carry that season
            IOrderedEnumerable<KodikMaterial> ranked = materials
                .OrderByDescending(x => x.Translation?.Type == "voice");
            if (season.HasValue) {
                ranked = ranked.OrderByDescending(x => x.Seasons?.ContainsKey(season.Value.ToString()) == true);
            }
            var dubs = ranked
                .GroupBy(x => x.Translation?.Title ?? x.Id ?? "", StringComparer.OrdinalIgnoreCase)
                .SelectMany(x => x.Take(1))
                .Take(MaxDubs)
                .ToArray();

            var streams = new List<MediaStream>();
            foreach (var dub in dubs) {
                var stream = await GetDubStreamAsync(dub, season, episode, cancellationToken);
                if (stream != null) { streams.Add(stream); }
            }

            if (streams.Count == 0) {
                logger.LogWarning("Kodik: {Id} s{Season}e{Episode} has no playable links", id, season, episode);
                return [];
            }

            // only non-empty results are cached - an unavailable episode must be retried
            var streamsArray = streams.ToArray();
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        // embed page -> player script -> /ftor endpoint -> decrypted solodcdn manifest
        async Task<MediaStream?> GetDubStreamAsync(KodikMaterial dub, int? season, int? episode, CancellationToken cancellationToken) {
            var embedLink = ResolveEmbedLink(dub, season, episode);
            if (string.IsNullOrWhiteSpace(embedLink)) { return null; }

            var embedUrl = embedLink.StartsWith("//", StringComparison.Ordinal) ? "https:" + embedLink : embedLink;
            var isSerial = embedUrl.Contains("/serial/", StringComparison.Ordinal);
            if (isSerial) {
                // serials address one episode through the query; movies ignore it
                embedUrl += $"?min_age=16&first_url=false&season={season ?? 1}&episode={episode ?? 1}";
            }

            var html = await FetchAsync(embedUrl, cancellationToken);
            if (string.IsNullOrWhiteSpace(html)) { return null; }

            var urlParamsMatch = Regex.Match(html, "urlParams\\s*=\\s*'([^']+)'");
            var vType = Regex.Match(html, "vInfo\\.type\\s*=\\s*'([^']+)'").Groups[1].Value;
            var vHash = Regex.Match(html, "vInfo\\.hash\\s*=\\s*'([^']+)'").Groups[1].Value;
            var vId = Regex.Match(html, "vInfo\\.id\\s*=\\s*'([^']+)'").Groups[1].Value;
            var doc = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(html, cancellationToken);
            var scriptSrc = doc.QuerySelector("script[src^='/assets/js/']")?.GetAttribute("src") ?? "";
            if (!urlParamsMatch.Success || vHash == "" || vId == "" || scriptSrc == "") {
                logger.LogWarning("Kodik: embed {EmbedUrl} is missing player data", embedUrl);
                return null;
            }

            KodikUrlParams? urlParams;
            try {
                urlParams = await JsonSerializerExt.DeserializeAsync<KodikUrlParams>(urlParamsMatch.Groups[1].Value);
            } catch (JsonException) {
                urlParams = null;
            }
            if (urlParams == null) { return null; }

            var js = await FetchAsync(playerBaseUri + scriptSrc, cancellationToken);
            if (string.IsNullOrWhiteSpace(js)) { return null; }

            var endpoint = FindFtorEndpoint(js);
            if (string.IsNullOrEmpty(endpoint)) {
                logger.LogWarning("Kodik: player script {Script} has no ftor endpoint", scriptSrc);
                return null;
            }

            var links = await GetFtorLinksAsync(playerBaseUri + endpoint, urlParams, vType, vHash, vId, cancellationToken);
            if (links == null || links.Count == 0) { return null; }

            // every key is scanned - the key is a hint and the file behind it may be lower
            // (the decrypted url carries the real quality), so the highest real quality wins
            var bestUrl = (string?)null;
            var bestQuality = 0;
            foreach (var key in links.Keys) {
                foreach (var link in links[key]) {
                    var url = DecryptSrc(link.Src);
                    if (url == null) { continue; }

                    var quality = ExtractQuality(url) ?? (int.TryParse(key, out var q) ? q : 0);
                    if (quality > bestQuality) {
                        bestQuality = quality;
                        bestUrl = url;
                    }
                }
            }

            if (bestUrl == null) { return null; }

            var translation = dub.Translation?.Title;
            // the studio travels in the quality field so GetMedia can name the audio track
            var qualityField = bestQuality > 0 ? bestQuality.ToString() : "0";
            if (!string.IsNullOrWhiteSpace(translation)) {
                qualityField += "|" + Uri.EscapeDataString(translation.Trim());
            }
            return new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = bestQuality > 0 ? $"[{ServiceName}]\n[{bestQuality}p]" : $"[{ServiceName}]",
                Title = translation,
                Translation = translation,
                Quality = bestQuality,
                Url = new MediaLink(new Uri(bestUrl), ServiceName, MediaFormatType.HLS, qualityField, MediaProxyType.Proxy).GetUri().ToString()
            };
        }

        // a per-episode link addresses exactly this episode; the season link is the
        // fallback when the episode is not enumerated, and the material's own link
        // (a serial embed addressed through the season/episode query) when the api
        // returned no seasons at all (movies, season-less materials)
        internal static string? ResolveEmbedLink(KodikMaterial dub, int? season, int? episode) {
            if (season.HasValue && dub.Seasons != null
                    && dub.Seasons.TryGetValue(season.Value.ToString(), out var seasonInfo)) {
                if (episode.HasValue && seasonInfo.Episodes != null
                        && seasonInfo.Episodes.TryGetValue(episode.Value.ToString(), out var episodeLink)
                        && !string.IsNullOrWhiteSpace(episodeLink)) {
                    return episodeLink;
                }
                if (!string.IsNullOrWhiteSpace(seasonInfo.Link)) { return seasonInfo.Link; }
            }
            return dub.Link;
        }

        // searches kodik by imdb/kp id; results are cached per source id
        async Task<KodikMaterial[]?> SearchAsync(string id, CancellationToken cancellationToken) {
            var ckSearch = CACHE_KEY_SEARCH.Replace("[id]", id);
            var cached = cache.Get<KodikMaterial[]>(ckSearch);
            if (cached != null) { return cached; }

            KodikMaterial[] materials;
            { var client = GetHttpClient();
                var idKey = id.StartsWith(kpPrefix) ? "kinopoisk_id" : "imdb_id";
                var idValue = id.StartsWith(kpPrefix) ? id.Substring(kpPrefix.Length) : id;
                var form = new Dictionary<string, string> {
                    ["token"] = apiKey,
                    [idKey] = idValue,
                    ["limit"] = "50",
                    // per-season materials carry their seasons/episodes only with this
                    ["with_episodes"] = "true"
                };
                using var response = await client.PostAsync(searchUri, new FormUrlEncodedContent(form), cancellationToken);
                if (!response.IsSuccessStatusCode) {
                    logger.LogWarning("Kodik: search for {Id} failed: {StatusCode}", id, response.StatusCode);
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var searchResponse = await JsonSerializerExt.DeserializeAsync<KodikSearchResponse>(json);
                materials = searchResponse?.Results ?? [];
            }

            if (materials.Length == 0) {
                // negative cache - avoid hammering the search on unknown ids
                cache.Set(ckSearch, materials, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return materials;
            }

            cache.Set(ckSearch, materials, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            return materials;
        }

        async Task<Dictionary<string, KodikFtorLink[]>?> GetFtorLinksAsync(string ftorUri, KodikUrlParams urlParams, string vType, string vHash, string vId, CancellationToken cancellationToken) {
            var client = GetHttpClient();
            var form = new Dictionary<string, string> {
                ["hash"] = vHash,
                ["id"] = vId,
                ["type"] = vType,
                ["d"] = urlParams.D ?? "",
                ["d_sign"] = urlParams.DSign ?? "",
                ["pd"] = urlParams.Pd ?? "",
                ["pd_sign"] = urlParams.PDSign ?? "",
                // ref arrives url-encoded in the page; an empty ref makes /ftor 500
                ["ref"] = Uri.UnescapeDataString(urlParams.Ref ?? ""),
                ["ref_sign"] = urlParams.RefSign ?? "",
                ["bad_user"] = "true",
                ["cdn_is_working"] = "true"
            };

            using var response = await client.PostAsync(ftorUri, new FormUrlEncodedContent(form), cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("Kodik: ftor {FtorUri} failed: {StatusCode}", ftorUri, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var ftorResponse = await JsonSerializerExt.DeserializeAsync<KodikFtorResponse>(json);
            return ftorResponse?.Links;
        }

        // the player script base64-encodes the ftor endpoint in an atob(...) call;
        // the fallback is the python-parser slice around the $.ajax invocation
        internal static string? FindFtorEndpoint(string js) {
            var atob = Regex.Match(js, "atob\\(\"([A-Za-z0-9+/=]+)\"\\)");
            if (atob.Success) {
                try {
                    var endpoint = NormalizeEndpoint(Encoding.UTF8.GetString(Convert.FromBase64String(atob.Groups[1].Value)));
                    if (endpoint != null) { return endpoint; }
                } catch (FormatException) {
                    // fall through to the slice
                }
            }

            var ajax = js.IndexOf("$.ajax", StringComparison.Ordinal);
            if (ajax < 0) { return null; }

            var start = ajax + 30;
            var end = js.IndexOf("cache:!1", StringComparison.Ordinal);
            if (start <= 0 || end <= start) { return null; }

            var slice = js.Substring(start, end - start - 3);
            try {
                return NormalizeEndpoint(Encoding.UTF8.GetString(Convert.FromBase64String(slice)));
            } catch (FormatException) {
                return null;
            }
        }

        // the decoded endpoint is a path ("/ftor"); anything without a slash is not one
        static string? NormalizeEndpoint(string decoded) {
            var endpoint = decoded.Trim().TrimEnd('/');
            if (!endpoint.StartsWith("/", StringComparison.Ordinal) || endpoint.Length < 2) { return null; }

            return endpoint;
        }

        // the src is caesar-shifted base64; the winning shift is cached once found
        internal string? DecryptSrc(string? src) {
            if (string.IsNullOrWhiteSpace(src)) { return null; }

            var cached = Volatile.Read(ref caesarShift);
            var shifts = cached >= 0
                ? new[] { cached }.Concat(Enumerable.Range(0, 26).Where(x => x != cached))
                : Enumerable.Range(0, 26);

            foreach (var shift in shifts) {
                var url = TryDecodeSrc(src, shift);
                if (url != null) {
                    Volatile.Write(ref caesarShift, shift);
                    return url;
                }
            }

            return null;
        }

        // shifts letters by n, keeps only base64 alphabet chars (the atob slice carries
        // stray quotes), re-pads and decodes; accepts hls manifests and mp4s
        internal static string? TryDecodeSrc(string src, int shift) {
            var sb = new StringBuilder(src.Length);
            foreach (var c in src) {
                if (c >= 'A' && c <= 'Z') { sb.Append((char)((c - 'A' + shift) % 26 + 'A')); }
                else if (c >= 'a' && c <= 'z') { sb.Append((char)((c - 'a' + shift) % 26 + 'a')); }
                else if (char.IsAsciiLetterOrDigit(c) || c == '+' || c == '/') { sb.Append(c); }
            }

            var b64 = sb.ToString();
            b64 += new string('=', (4 - b64.Length % 4) % 4);

            try {
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                // the decoded blob runs past the url into binary junk - stop at the first
                // extension. manifests first: ".../480.mp4:hls:manifest.m3u8" must not
                // truncate at the ".mp4" inside its own name
                var match = Regex.Match(text, "https?://\\S+?\\.m3u8");
                if (!match.Success) { match = Regex.Match(text, "https?://\\S+?\\.mp4"); }
                return match.Success ? match.Value : null;
            } catch (FormatException) {
                return null;
            }
        }

        // the manifest path carries the real quality: .../{q}.mp4:hls:manifest.m3u8
        static int? ExtractQuality(string url) {
            var match = Regex.Match(url, "/(?<quality>[0-9]{3,4})\\.mp4");
            return match.Success ? int.Parse(match.Groups["quality"].Value) : null;
        }

        async Task<string?> FetchAsync(string uri, CancellationToken cancellationToken) {
            var client = GetHttpClient();
            using var response = await client.GetAsync(uri, cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("Kodik: {Uri} failed: {StatusCode}", uri, response.StatusCode);
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        public async Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            var parts = (link.Quality ?? "").Split('|');
            var studio = parts.Length > 1 ? Uri.UnescapeDataString(parts[1]) : "";
            var bandwidth = int.TryParse(parts[0], out var q) && q > 0 ? q * 10000 : 1000000;

            var client = GetHttpClient();
            using var response = await client.GetAsync(link.SourceUri, cancellationToken);
            response.EnsureSuccessStatusCode();
            var playlist = await response.Content.ReadAsStringAsync(cancellationToken);

            return new PlaylistMediaSource("application/vnd.apple.mpegurl",
                Encoding.UTF8.GetBytes(BuildAudioTaggedMaster(playlist, link.SourceUri, studio, bandwidth)));
        }

        // solodcdn serves one muxed media playlist per dub - stremio labels its only audio
        // track by probing it (the bare language, e.g. "Russian"). declare the dub studio as
        // a named audio rendition in a master so the player shows the studio instead.
        static string BuildAudioTaggedMaster(string playlist, Uri sourceUri, string studio, int bandwidth) {
            var mediaUri = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(sourceUri.ToString()));
            var name = string.IsNullOrWhiteSpace(studio) ? "Russian" : studio;

            var sb = new StringBuilder();
            sb.Append("#EXTM3U\n");
            sb.Append($"#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"kodik-audio\",NAME=\"{name}\",LANGUAGE=\"ru\",DEFAULT=YES,AUTOSELECT=YES\n");

            if (playlist.Contains("#EXT-X-STREAM-INF")) {
                // already a master - bind every variant to the studio track
                foreach (var line in playlist.Replace("\r\n", "\n").Split('\n')) {
                    if (line.StartsWith("#EXT-X-STREAM-INF")) {
                        sb.AppendLine(line.Contains("AUDIO=") ? line : line + ",AUDIO=\"kodik-audio\"");
                    } else if (!line.StartsWith("#EXTM3U")) {
                        sb.AppendLine(line);
                    }
                }
                return sb.ToString();
            }

            // media playlist - wrap it
            sb.Append($"#EXT-X-STREAM-INF:BANDWIDTH={bandwidth},AUDIO=\"kodik-audio\"\n");
            sb.Append(mediaUri).Append('\n');
            return sb.ToString();
        }
    }
}