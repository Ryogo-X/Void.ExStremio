using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Alloha.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Alloha {
    // Alloha (allplay) - kp/imdb native catalog on api.alloha.tv, streams on the userplay.live /
    // play-revers.live cdn with a 2160p ladder and per-title multi-audio (up to 17 voice-overs).
    //
    // the whole chain is pure http over libcurl-impersonate (chrome154 fingerprint - the edge gate
    // rejects .NET Schannel ClientHellos): api.alloha.tv -> dynamic player embed url ->
    // GET that page -> viewporti/refToken/loadId/actId from the html -> POST /bnsi/movies/{actId}.
    // the borth header is `{fpHex}|perm(perm(viewporti, egP), gzP)` (byte-exact match to the player
    // bundle's gE/gg/gz shuffle of its viewporti meta tag). the gate is strict about headers
    // (accept-language exactly `ru-RU`, same-origin sec-fetch on the xhr) and about the token
    // matching the embed url's own `token` query param. the node flips 200/404 on identical
    // requests within tens of seconds; spaced fresh-loadId retries catch the 200 state.
    // /bnsi returns the hls ladder; master/variant/segment fetch carries a static
    // `authorizations: Bearer` blob + `accepts-controls` + a regenerated borth.
    class AllohaCdnProvider : MediaProviderBase, IMediaProvider {
        // ============================================================
        // every hardcoded value - all before any method
        // ============================================================

        const string serviceName = "Alloha";
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        // catalog api + referer that passes the iframe guard (no referer -> 404 stub)
        const string apiBaseUri = "https://api.alloha.tv/";
        const string allohaReferer = "https://alloha.tv/";
        // single partner token used for the catalog API call; the catalog response's own iframe
        // carries its token param, parsed dynamically for the mint. catalogToken (04941a9a…,
        // alloha's server-side master key) and embedToken (17b680b1…, kinogo's key, exposed
        // client-side in the embed iframe src) are interchangeable for the catalog (verified live:
        // both answer identically); embedToken is the client-visible one
        const string embedToken = "17b680b1b3b643b62ab92e2916abf3";

        // browser document/xhr headers (the edge gate is strict: accept-language exactly ru-RU)
        const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36";
        const string secChUa = "\"Google Chrome\";v=\"154\", \"Chromium\";v=\"154\", \"Not(A:Brand\";v=\"24\"";
        const string secChUaMobile = "?0";
        const string secChUaPlatform = "\"Windows\"";
        const string docAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7";
        const string ruRu = "ru-RU";
        const string xhrAccept = "*/*";
        const string xhrContentType = "application/x-www-form-urlencoded; charset=UTF-8";
        const string xhrRequestedWith = "XMLHttpRequest";
        const string upgradeInsecureRequests = "1";
        const string secFetchSameOrigin = "same-origin";
        const string secFetchCrossSite = "cross-site";
        const string secFetchCors = "cors";
        const string secFetchEmpty = "empty";
        const string secFetchUser = "?1";
        // the cdn master/variant fetch replays the browser's own headers verbatim
        const string cdnAcceptLanguage = "en-US,en;q=0.9";

        // player node routes
        const string bnsiMoviesRoute = "/bnsi/movies/";
        const string buildRoute = "/build/";

        // cdn playback route back through this provider
        const string streamPlayRoute = "/stream/play";
        // the player node flips 200/404 on identical requests (measured: 404x3 at 1s spacing, then
        // 200x6 starting ~40s later; a bad stretch reached 2m47s once). spaced retries with a fresh
        // page GET (fresh one-shot loadId) catch the 200 state; 8 attempts x 15s = 120s internal
        // coverage per GetStreams call
        const int mintMaxAttempts = 30;
        const int mintRetryDelaySeconds = 5;
        // require this many consecutive probe 200s before firing the real shot, so the node is in a
        // stable stretch and the real shot is likely to land 200 too (the edge flips on a seconds
        // scale; two probes ~15s apart both 200 means the stretch is holding)
        const int mintStabilityProbes = 2;
        // the catalog API only ever hands out assistant.standoffyc.com (86/86 titles), which flips
        // 200/404 on a seconds scale. give it a short budget, then fall back to the stable kinogo
        // nodes (stravers.live 48/48 embeds, allarknow.online) - the catalog's token_movie serves on
        // any alloha player domain (verified fungible), so the fallback mints the same title
        const int catalogMaxAttempts = 6;
        static readonly string[] fallbackNodeOrigins = [
            "https://assistant.stravers.live",
            "https://assistant.allarknow.online",
        ];
        // cdn host suffixes CanGetMedia matches
        const string userplaySuffix = ".userplay.live";
        const string playReversSuffix = ".play-revers.live";

        // the player bundle version the EgP/GzP viewporti permutations were recovered from; when a
        // node serves a different bundle the permutations may be stale - log loudly so rotation is
        // visible instead of silently minting a wrong borth
        const string knownBundleHash = "56333d54";
        // the borth fingerprint hex is derived per host (sha256 of the host); borth is telemetry -
        // the edge answers /bnsi without the right value, so a stable derivation costs nothing
        const string borthSalt = "alloha:borth:";
        // the player bundle's gE/gg/gz shuffle turns <meta name=viewporti> into the borth payload:
        // two 88-entry permutations recovered from app.56333d54.js, verified against a live borth
        static readonly int[] EgP = [82, 86, 4, 12, 20, 28, 36, 44, 52, 60, 68, 76, 84, 8, 24, 40, 56, 72, 16, 48, 80, 32, 64, 0, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 2, 6, 10, 14, 18, 22, 26, 30, 34, 38, 42, 46, 50, 54, 58, 62, 66, 70, 74, 78, 33, 35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 17, 19, 21, 23, 25, 27, 29, 31, 9, 11, 13, 15, 5, 7, 3, 1];
        static readonly int[] GzP = [2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 32, 34, 36, 38, 40, 42, 44, 46, 48, 50, 52, 54, 56, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76, 78, 80, 82, 84, 86, 1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33, 35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 0];

        // ============================================================
        // instance state
        // ============================================================

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<AllohaCdnProvider> logger;
        // session headers harvested per master uri (the master/variant/segment uris are signed for
        // the /bnsi run that minted them, so the referer travels with the uri)
        readonly ConcurrentDictionary<string, AllohaSession> sessions = new();
        // variant/segment uris are not keyed in `sessions` (only the master uris are), so the most
        // recently minted session is the fallback: playback always follows its own GetStreams call
        volatile AllohaSession? lastSession;

        // ============================================================
        // methods
        // ============================================================

        public override string ServiceName {
            get { return serviceName; }
        }

        // the borth fingerprint hex for a host: always derived from the host, no hardcoded values
        static string ResolveFpHex(string origin) {
            var host = Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Host : origin;
            return ComputeBorthHex(host);
        }

        static string ComputeBorthHex(string appBundleName) {
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(borthSalt + appBundleName));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public AllohaCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<AllohaCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
            CACHE_KEY_EMPTY = $"{ServiceName}:EMPTY:[id]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return IsAllohaCdn(link.SourceUri.Host);
        }

        static bool IsAllohaCdn(string host) {
            return host.EndsWith(userplaySuffix, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(playReversSuffix, StringComparison.OrdinalIgnoreCase);
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var ckEmpty = CACHE_KEY_EMPTY.Replace("[id]", id);
            if (cache.Get<bool>(ckEmpty)) { return []; }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS.Replace("[id]", id).Replace("[se]", seKey);
            var cached = cache.Get<MediaStream[]>(ckStreams);
            if (cached != null) { return cached; }

            var catalog = await FetchCatalogAsync(id, cancellationToken);
            if (catalog == null || string.IsNullOrWhiteSpace(catalog.Value.TokenMovie)) {
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            // mint on the catalog API's own iframe host (parsed dynamically, no hardcoded node).
            // MintOnAsync probe-then-fires with a stability gate and retries on a fresh page GET /
            // loadId. only the deterministic catalog miss is cached negative; transient failures are not
            AllohaSession session = null!;
            var working = new List<(AllohaHlsSource Track, string MasterUrl, int Quality)>();
            try {
                session = await MintAsync(catalog.Value.TokenMovie, catalog.Value.IframeUrl, cancellationToken);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: /bnsi mint failed for {Id}", id);
                return [];
            }
            // empty ladder from a 200 /bnsi is transient node state - do NOT cache negative, or a
            // retry within the 1-min negative ttl is swallowed and the title stays empty
            if (session.HlsSource == null || session.HlsSource.Length == 0) {
                return [];
            }

            // resolve each track on a working master node: try qualities highest-first, and for each
            // quality the primary (userplay) and fallback (play-revers) urls - one pass, no re-mint
            foreach (var track in session.HlsSource) {
                if (track.Quality == null || track.Quality.Count == 0) { continue; }
                var sortedKeys = track.Quality.Keys
                    .OrderByDescending(k => int.TryParse(k, out var h) ? h : 0)
                    .ToList();
                bool resolved = false;
                foreach (var key in sortedKeys) {
                    if (resolved) { break; }
                    var quality = int.TryParse(key, out var q) ? q : 0;
                    var masterRaw = track.Quality[key]!;
                    var urls = masterRaw.Contains(" or ", StringComparison.Ordinal)
                        ? masterRaw.Split(" or ").Select(u => u.Trim()).Where(u => !string.IsNullOrWhiteSpace(u)).ToList()
                        : new List<string> { masterRaw.Trim() };
                    foreach (var masterUrl in urls) {
                        if (await ProbeMasterAsync(masterUrl, session)) {
                            working.Add((track, masterUrl, quality));
                            resolved = true;
                            break;
                        }
                    }
                }
            }

            // movies: one stream per voice-over at its top quality. the master uri is the session-
            // signed userplay master; GetMedia rewrites its variants/segments back through /stream/play
            var streams = new List<MediaStream>();
            foreach (var (track, masterUrl, quality) in working) {
                logger.LogInformation("Alloha: master for track {Label} -> {Master}", track.Label, masterUrl);
                sessions[masterUrl] = session;
                // the /stream/play route binds format+quality as required query params
                var encodedMaster = Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(masterUrl)));
                streams.Add(new MediaStream() {
                    ProviderName = ServiceName,
                    CdnName = ServiceName.ToLowerInvariant(),
                    Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                    // the voice-over label keeps the per-track streams distinct in the aggregator's
                    // cdn+name+title dedupe (they all share the same quality)
                    Title = string.IsNullOrWhiteSpace(track.Label) ? meta?.Name : track.Label,
                    Translation = ResolveTranslationLang(track.Label),
                    Quality = quality,
                    Url = $"{streamPlayRoute}/{encodedMaster}?source={serviceName}&format={MediaFormatType.HLS}&quality={quality}"
                });
            }

            if (streams.Count == 0) { return []; }

            var arr = streams.ToArray();
            cache.Set(ckStreams, arr, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return arr;
        }

        // alloha spells voice-overs as "(Russian) Профессиональный (дублированный)" etc. - map the
        // leading language tag to iso 639 for the aggregator's dedupe/label
        static string? ResolveTranslationLang(string? label) {
            if (string.IsNullOrEmpty(label)) { return null; }
            if (label.StartsWith("(Russian)", StringComparison.OrdinalIgnoreCase) || label.Contains("рус", StringComparison.OrdinalIgnoreCase)) { return "ru"; }
            if (label.StartsWith("(Ukrainian)", StringComparison.OrdinalIgnoreCase) || label.Contains("укр", StringComparison.OrdinalIgnoreCase)) { return "uk"; }
            if (label.StartsWith("(English)", StringComparison.OrdinalIgnoreCase) || label.Contains("англ", StringComparison.OrdinalIgnoreCase)) { return "en"; }
            return null;
        }

        // the catalog hands back the token_movie plus the *dynamic* player embed url (a rotating
        // node host + the catalog token in its query); the embed url is the player page we mint on
        async Task<(string? TokenMovie, string? IframeUrl, string? Name)?> FetchCatalogAsync(string id, CancellationToken cancellationToken) {
            var param = id.StartsWith(kpPrefix)
                ? $"kp={id.Substring(kpPrefix.Length)}"
                : $"imdb={Uri.EscapeDataString(id)}";
            var url = $"{apiBaseUri}?token={embedToken}&{param}";

            var (status, body) = CurlImpersonateClient.Request(url, new Dictionary<string, string> {
                ["user-agent"] = userAgent,
                ["referer"] = allohaReferer,
            });
            if (status < 200 || status >= 300) {
                logger.LogWarning("Alloha: catalog for {Id} answered {StatusCode}", id, status);
                return null;
            }

            AllohaApi? api;
            try {
                api = JsonSerializer.Deserialize<AllohaApi>(Encoding.UTF8.GetString(body), JsonSerializerOptions.Web);
            } catch (JsonException) {
                return null;
            }

            var tokenMovie = api?.Data?.TokenMovie;
            // prefer the main embed; fall back to the first translation iframe, then a constructed url
            var iframe = api?.Data?.Iframe;
            if (string.IsNullOrWhiteSpace(iframe) && api?.Data?.TranslationIframe != null) {
                foreach (var t in api.Data.TranslationIframe.Values) {
                    if (!string.IsNullOrWhiteSpace(t.Iframe)) { iframe = t.Iframe; break; }
                }
            }
            if (string.IsNullOrWhiteSpace(tokenMovie)) { return null; }
            return (tokenMovie, iframe, api?.Data?.Name);
        }

        // pure-http mint on the catalog API's own iframe host. the catalog hands back a dynamic
        // player embed url per title; parse origin + token from its query string and mint there -
        // no hardcoded node. the nodes are fungible (the catalog's token_movie serves on any alloha
        // player domain), so the catalog's assignment is as good as any. GET the player page with
        // the exact browser document headers (referer passes the iframe guard), parse
        // viewporti/refToken/loadId/actId, then probe-then-fire the one-shot /bnsi with the
        // viewporti-derived borth and same-origin sec-fetch headers. MintOnAsync retries with a
        // fresh page GET / loadId on a 404.
        async Task<AllohaSession> MintAsync(string tokenMovie, string iframeUrl, CancellationToken cancellationToken) {
            if (!Uri.TryCreate(iframeUrl, UriKind.Absolute, out var iframeUri)) {
                throw new InvalidOperationException("Alloha: catalog iframe url is not absolute");
            }
            var catalogOrigin = $"{iframeUri.Scheme}://{iframeUri.Host}";
            var token = embedToken;
            foreach (var (k, v) in ParseQuery(iframeUri.Query)) {
                if (k == "token" && !string.IsNullOrWhiteSpace(v)) { token = v; }
            }

            // ordered candidates: the catalog's dynamic host first (short budget - it flips), then
            // the stable fallback nodes, each tried once and deduped against the catalog host
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { catalogOrigin };
            var candidates = new List<(string Origin, string Token, int MaxAttempts)> {
                (catalogOrigin, token, catalogMaxAttempts),
            };
            foreach (var fb in fallbackNodeOrigins) {
                if (tried.Add(fb)) { candidates.Add((fb, embedToken, mintMaxAttempts)); }
            }

            foreach (var (origin, candToken, maxAttempts) in candidates) {
                var pageUrl = $"{origin}/?token_movie={tokenMovie}&token={candToken}";
                var session = await MintOnAsync(pageUrl, origin, candToken, allohaReferer, tokenMovie, maxAttempts, cancellationToken);
                if (session != null) { return session; }
            }
            throw new InvalidOperationException("Alloha: /bnsi never answered 200 on any candidate node");
        }

        // exact document headers for the player page GET; referer passes the iframe guard
        static Dictionary<string, string> DocHeaders(string referer = allohaReferer) => new() {
            ["accept"] = docAccept,
            ["accept-language"] = ruRu,
            ["referer"] = referer,
            ["upgrade-insecure-requests"] = upgradeInsecureRequests,
            ["user-agent"] = userAgent,
            ["sec-ch-ua"] = secChUa,
            ["sec-ch-ua-mobile"] = secChUaMobile,
            ["sec-ch-ua-platform"] = secChUaPlatform,
        };

        // exact xhr headers - same-origin sec-fetch (the browser's in-page /bnsi fetch is same-origin
        // on the player host), accept-language exactly `ru-RU`
        static Dictionary<string, string> XhrHeaders(string origin, string referer, string borth) => new() {
            ["accept"] = xhrAccept,
            ["accept-language"] = ruRu,
            ["origin"] = origin,
            ["referer"] = referer,
            ["user-agent"] = userAgent,
            ["x-requested-with"] = xhrRequestedWith,
            ["sec-ch-ua"] = secChUa,
            ["sec-ch-ua-mobile"] = secChUaMobile,
            ["sec-ch-ua-platform"] = secChUaPlatform,
            ["sec-fetch-site"] = secFetchSameOrigin,
            ["sec-fetch-mode"] = secFetchCors,
            ["sec-fetch-dest"] = secFetchEmpty,
            ["borth"] = borth,
            ["content-type"] = xhrContentType,
        };

        record PlayerParams(string Viewporti, string Ref, string Lid, string ActId, string PageHtml);

        static PlayerParams? ParsePlayerPage(string html) {
            var vp = Regex.Match(html, "name=[\"']viewporti[\"']\\s+content=[\"']([^\"']+)[\"']").Groups[1].Value;
            var rf = Regex.Match(html, "refToken\\s*:\\s*'([^']+)'").Groups[1].Value;
            var ld = Regex.Match(html, "loadId:\\s*'([^']+)'").Groups[1].Value;
            var ac = Regex.Match(html, "\"active\"\\s*:\\s*\\{[^}]*\"id\"\\s*:\\s*(\\d+)").Groups[1].Value;
            if (string.IsNullOrWhiteSpace(vp) || string.IsNullOrWhiteSpace(rf) || string.IsNullOrWhiteSpace(ld) || string.IsNullOrWhiteSpace(ac)) {
                return null;
            }
            return new PlayerParams(vp, rf, ld, ac, html);
        }

        // probe-then-fire: the node answers 200 or 404 on identical requests depending on the
        // instant, so we never fire the real /bnsi blind. each cycle: GET the page (fresh one-shot
        // loadId), fire a throwaway /bnsi probe on it. only when the probe answers 200 - proving the
        // node is live at this instant - do we GET a fresh page and fire the real /bnsi on a fresh
        // loadId. the first real shot therefore lands only after a confirmed-200 probe, which is the
        // deterministic path to a first-try mint. a probe 404 means the node is down: delay and
        // re-probe. the loadId is one-shot, so every shot uses a fresh page GET.
        async Task<AllohaSession?> MintOnAsync(string pageUrl, string origin, string token, string referer, string tokenMovie, int maxAttempts, CancellationToken cancellationToken) {
            logger.LogInformation("Alloha: minting on {Origin} ({PageUrl})", origin, pageUrl);

            var consecutiveProbe200 = 0;
            for (var cycle = 0; cycle < maxAttempts; cycle++) {
                if (cycle > 0) { await Task.Delay(TimeSpan.FromSeconds(mintRetryDelaySeconds), cancellationToken); }

                // probe page GET -> fresh loadId
                PlayerParams? probeCap = await FetchPageAsync(pageUrl, origin, referer, cancellationToken, cycle, "probe");
                if (probeCap == null) { consecutiveProbe200 = 0; continue; }

                var fpHex = ResolveFpHex(origin);
                var probeBorth = BuildBorthFromViewporti(fpHex, probeCap.Viewporti);
                var probeBody = $"token={token}&av1=true&autoplay=0&_ref={probeCap.Ref}&lid={probeCap.Lid}&audio=&subtitle=";
                int probeStatus;
                try {
                    var probe = CurlImpersonateClient.Request($"{origin}{bnsiMoviesRoute}{probeCap.ActId}", XhrHeaders(origin, pageUrl, probeBorth), probeBody);
                    probeStatus = probe.Status;
                    logger.LogInformation("Alloha: probe /bnsi cycle {Cycle} -> {Status} ({Origin})", cycle, probeStatus, origin);
                } catch (HttpRequestException) {
                    consecutiveProbe200 = 0;
                    continue;
                }
                if (probeStatus < 200 || probeStatus >= 300) { consecutiveProbe200 = 0; continue; }

                consecutiveProbe200++;
                // stability gate: only fire the real shot once the node has answered 200 on this
                // many consecutive probes - the edge flips on a seconds scale, so a single 200 probe
                // doesn't guarantee the next shot lands 200; two probes ~15s apart both 200 means the
                // stretch is holding and the real shot is likely to land too
                if (consecutiveProbe200 < mintStabilityProbes) { continue; }

                // node confirmed stable -> fresh page GET, real /bnsi on a fresh loadId
                PlayerParams? realCap = await FetchPageAsync(pageUrl, origin, referer, cancellationToken, cycle, "real");
                if (realCap == null) { continue; }

                var realBorth = BuildBorthFromViewporti(fpHex, realCap.Viewporti);
                var realBody = $"token={token}&av1=true&autoplay=0&_ref={realCap.Ref}&lid={realCap.Lid}&audio=&subtitle=";
                try {
                    var response = CurlImpersonateClient.Request($"{origin}{bnsiMoviesRoute}{realCap.ActId}", XhrHeaders(origin, pageUrl, realBorth), realBody);
                    logger.LogInformation("Alloha: real /bnsi cycle {Cycle} -> {Status} ({Origin})", cycle, response.Status, origin);
                    if (response.Status >= 200 && response.Status < 300) {
                        var bnsiJson = Encoding.UTF8.GetString(response.Body);
                        AllohaBnsi? bnsi;
                        try {
                            bnsi = JsonSerializer.Deserialize<AllohaBnsi>(bnsiJson, JsonSerializerOptions.Web);
                        } catch (JsonException) {
                            return null;
                        }
                        if (bnsi?.HlsSource == null || bnsi.HlsSource.Length == 0) {
                            logger.LogInformation("Alloha: real /bnsi 200 but empty ladder ({Origin}) cycle {Cycle}", origin, cycle);
                            continue;
                        }

                        var bearer = await ExtractBearerBlobAsync(realCap.PageHtml, origin, pageUrl, cancellationToken);
                        if (string.IsNullOrWhiteSpace(bearer)) {
                            logger.LogWarning("Alloha: bearer blob extraction failed for {Origin} - cdn fetches will 403 without it", origin);
                        }
                        var session = new AllohaSession {
                            HlsSource = bnsi.HlsSource,
                            Authorizations = string.IsNullOrWhiteSpace(bearer) ? null : $"Bearer {bearer}",
                            AcceptsControls = RandomNumberGeneratorHexString(16),
                            Referer = pageUrl,
                            PlayerOrigin = origin,
                            BorthHex = fpHex,
                            Viewporti = realCap.Viewporti
                        };
                        lastSession = session;
                        return session;
                    }
                } catch (HttpRequestException ex) {
                    logger.LogWarning(ex, "Alloha: real /bnsi failed for {Origin}", origin);
                }
            }
            return null;
        }

        // GET the player page and parse viewporti/refToken/loadId/actId; null on a non-2xx, a
        // request failure, or a stub page missing params
        async Task<PlayerParams?> FetchPageAsync(string pageUrl, string origin, string referer, CancellationToken cancellationToken, int cycle, string phase) {
            string html;
            try {
                var page = CurlImpersonateClient.Request(pageUrl, DocHeaders(referer));
                if (page.Status < 200 || page.Status >= 300) {
                    logger.LogInformation("Alloha: {Phase} page GET -> {Status} ({Origin}) cycle {Cycle}", phase, page.Status, origin, cycle);
                    return null;
                }
                html = Encoding.UTF8.GetString(page.Body);
            } catch (HttpRequestException ex) {
                logger.LogWarning(ex, "Alloha: {Phase} page GET failed for {Origin} cycle {Cycle}", phase, origin, cycle);
                return null;
            }
            var cap = ParsePlayerPage(html);
            if (cap == null) {
                logger.LogInformation("Alloha: {Phase} page params missing for {Origin} (len {Len}) cycle {Cycle}", phase, origin, html.Length, cycle);
            }
            return cap;
        }

        static string RandomNumberGeneratorHexString(int bytes) {
            var buf = new byte[bytes];
            System.Security.Cryptography.RandomNumberGenerator.Fill(buf);
            return Convert.ToHexString(buf);
        }

        // the player bundle (app.<hash>.js) carries the cdn bearer blob as its longest quoted
        // base64-ish literal; pull it live from the node's own bundle so a bundle-version rotation
        // doesn't strand the hardcoded constant. returns null when the page/bundle can't be read
        async Task<string?> ExtractBearerBlobAsync(string pageHtml, string origin, string pageUrl, CancellationToken cancellationToken) {
            var match = Regex.Match(pageHtml, @"app\.[a-f0-9]{6,}\.js");
            if (!match.Success) { return null; }
            var bundleHash = match.Value.Replace("app.", "").Replace(".js", "");
            if (!string.Equals(bundleHash, knownBundleHash, StringComparison.OrdinalIgnoreCase)) {
                logger.LogWarning("Alloha: player bundle {Hash} differs from known {Known} - EgP/GzP viewporti permutations may be stale", bundleHash, knownBundleHash);
            }
            var bundleUrl = $"{origin}{buildRoute}{match.Value}";
            try {
                var response = CurlImpersonateClient.Request(bundleUrl, DocHeaders(pageUrl));
                if (response.Status < 200 || response.Status >= 300) { return null; }
                var js = Encoding.UTF8.GetString(response.Body);
                string? best = null;
                foreach (Match m in Regex.Matches(js, "[\"']([A-Za-z0-9+/]{200,}={0,2})[\"']")) {
                    var value = m.Groups[1].Value;
                    if (best == null || value.Length > best.Length) { best = value; }
                }
                return best;
            } catch (HttpRequestException) {
                return null;
            }
        }

        // borth = {fpHex}|{perm(perm(viewporti, egP), gzP)}: byte-exact to the player bundle's
        // gE/gg/gz shuffle of the page's viewporti meta tag (verified against a live /bnsi header;
        // its decoded payload is `{11-char clientId}|{unix ts}|{43-char session token}`).
        static string BuildBorthFromViewporti(string fpHex, string viewporti) {
            var enc = viewporti;
            if (viewporti.Length == EgP.Length) {
                enc = ApplyPerm(enc, EgP);
                enc = ApplyPerm(enc, GzP);
            }
            return $"{fpHex}|{enc}";
        }

        // out[p[i]] = src[i] - the player's gg(gE(s))/gz(s) shuffle, recovered empirically and
        // verified against the browser's own borth header
        static string ApplyPerm(string src, int[] p) {
            var o = new char[p.Length];
            for (var i = 0; i < p.Length && i < src.Length; i++) { o[p[i]] = src[i]; }
            return new string(o);
        }

        // minimal query-string parser (the embed url's token/token_movie params)
        static IEnumerable<(string Key, string Value)> ParseQuery(string query) {
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)) {
                var idx = pair.IndexOf('=');
                if (idx <= 0) { continue; }
                yield return (Uri.UnescapeDataString(pair[..idx]), Uri.UnescapeDataString(pair[(idx + 1)..]));
            }
        }

        // probe a master uri with the session's cdn headers; 200 means the node decrypts the signed
        // token (a 403 with x-vd: token_decrypt means this edge node is broken for this title)
        async Task<bool> ProbeMasterAsync(string masterUrl, AllohaSession session) {
            try {
                var headers = new Dictionary<string, string> {
                    ["origin"] = session.PlayerOrigin ?? "",
                    ["referer"] = session.Referer ?? "",
                    ["authorizations"] = session.Authorizations ?? "",
                    ["accepts-controls"] = session.AcceptsControls ?? "",
                    ["user-agent"] = userAgent,
                    ["sec-fetch-site"] = secFetchCrossSite,
                    ["sec-fetch-mode"] = secFetchCors,
                    ["sec-fetch-dest"] = secFetchEmpty,
                    ["sec-ch-ua"] = secChUa,
                    ["sec-ch-ua-mobile"] = secChUaMobile,
                    ["sec-ch-ua-platform"] = secChUaPlatform,
                    ["accept"] = docAccept,
                    ["accept-language"] = ruRu,
                };
                if (!string.IsNullOrWhiteSpace(session.BorthHex)) {
                    headers["borth"] = BuildBorthFromViewporti(session.BorthHex, session.Viewporti ?? "");
                }
                var (status, _) = CurlImpersonateClient.Request(masterUrl, headers, null, 20);
                return status == 200;
            } catch (HttpRequestException) {
                return false;
            }
        }

        public async Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            var uri = link.SourceUri.ToString();
            // variant/segment uris are not keyed in `sessions` - fall back to the most recent mint
            var session = sessions.TryGetValue(uri, out var s) ? s : lastSession;
            if (session == null) {
                // no session harvested in this process (restart / eviction) - the session headers
                // are gone, so the signed uri cannot be authorised; surface 502
                throw new HttpRequestException($"Alloha: no session for {uri}");
            }

            var headers = new Dictionary<string, string> {
                ["referer"] = session.Referer ?? "",
                // the cdn 403s anything without the player origin + fetch metadata - the browser's own
                // master fetch carries them, so replay them verbatim (the origin is the dynamic node the
                // session was minted on)
                ["origin"] = session.PlayerOrigin ?? "",
                ["sec-fetch-site"] = secFetchCrossSite,
                ["sec-fetch-mode"] = secFetchCors,
                ["sec-fetch-dest"] = secFetchEmpty,
                ["sec-fetch-user"] = secFetchUser,
                ["accept"] = docAccept,
                ["accept-language"] = cdnAcceptLanguage,
                ["user-agent"] = userAgent,
            };
            if (!string.IsNullOrWhiteSpace(session.Authorizations)) {
                headers["authorizations"] = session.Authorizations;
            }
            if (!string.IsNullOrWhiteSpace(session.AcceptsControls)) {
                headers["accepts-controls"] = session.AcceptsControls;
            }
            // the player's xhrSetup stamps a fresh borth (fingerprint hex + viewporti-derived payload)
            // on every .m3u8 fetch; replay it
            if (!string.IsNullOrWhiteSpace(session.BorthHex)) {
                headers["borth"] = BuildBorthFromViewporti(session.BorthHex, session.Viewporti ?? "");
            }
            if (range != null) {
                headers["range"] = range.ToString();
            }

            var response = CurlImpersonateClient.Request(uri, headers);
            if (response.Status < 200 || response.Status >= 300) {
                throw new HttpRequestException($"Alloha: cdn answered {response.Status} for {uri}");
            }

            var isPlaylist = uri.Contains(".m3u8", StringComparison.OrdinalIgnoreCase);
            if (isPlaylist) {
                var playlist = Encoding.UTF8.GetString(response.Body);
                playlist = RewritePlaylist(playlist, uri);
                return new PlaylistMediaSource("application/vnd.apple.mpegurl", Encoding.UTF8.GetBytes(playlist));
            }

            var body = response.Body;
            return new StreamMediaSource(
                "video/mp4",
                new MemoryStream(body),
                body.Length) {
                AcceptRanges = "bytes"
            };
        }

        // rewrite every variant/segment uri back through /stream/play so the player fetches them
        // with the alloha session headers (the generic /stream/proxy client lacks them)
        static string RewritePlaylist(string playlist, string baseUrl) {
            return Regex.Replace(playlist, "(?<uri>(https?://[^\\s\"\n]+|[^\\s\"\n]+\\.m3u8|[^\\s\"\n]+\\.ts|[^\\s\"\n]+\\.m4s))", m => {
                var raw = m.Groups["uri"].Value.Trim();
                if (string.IsNullOrWhiteSpace(raw) || raw.StartsWith("#")) { return raw; }
                var absolute = raw.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? raw
                    : new Uri(new Uri(baseUrl), raw).ToString();
                var encoded = Uri.EscapeDataString(Convert.ToBase64String(Encoding.UTF8.GetBytes(absolute)));
                return $"{streamPlayRoute}/{encoded}?source={serviceName}&format={MediaFormatType.HLS}&quality=0";
            });
        }

        class AllohaSession {
            public AllohaHlsSource[] HlsSource { get; set; } = [];
            public string? Authorizations { get; set; }
            public string? AcceptsControls { get; set; }
            public string? Referer { get; set; }
            // the dynamic player origin (scheme://host) the /bnsi run was minted on - the catalog
            // hands back a rotating node (miyagi-as / larkin-as / assistant …), so the cdn Origin
            // header has to travel with the session rather than a hardcoded host
            public string? PlayerOrigin { get; set; }
            // the per-bundle borth fingerprint hex, replayed on the master/variant/segment fetches
            public string? BorthHex { get; set; }
            // the page's viewporti - the borth payload is a fixed permutation of it
            public string? Viewporti { get; set; }
        }
    }
}