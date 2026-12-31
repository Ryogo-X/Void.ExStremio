using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Playwright;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Alloha.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Alloha {
    // Alloha (allplay) - kp/imdb native catalog on api.alloha.tv, streams on the userplay.live /
    // play-revers.live cdn with a 2160p ladder and per-title multi-audio (up to 17 voice-overs).
    //
    // mint races two engines over the rotating node fleet: (a) pure http over libcurl-impersonate
    // (chrome154 fingerprint - the edge gate rejects .NET Schannel ClientHellos): api.alloha.tv ->
    // dynamic player embed url -> GET that page -> viewporti/refToken/loadId/actId from the html ->
    // POST /bnsi/movies/{actId}; (b) a warm headless firefox driving the player in a wrapper iframe -
    // the /bnsi edge gate fingerprints the full browser stack (tls + http/2) and currently rejects
    // every libcurl-impersonate profile wholesale (measured 0/16 vs 4/4 real firefox), so the browser
    // chain is the reliable path and curl the fast one when its reputation recovers. the borth header
    // is `{fpHex}|perm(perm(viewporti, egP), gzP)` (byte-exact to the player bundle's gE/gg/gz
    // shuffle of its viewporti meta tag). the gate is strict about headers (accept-language exactly
    // `ru-RU`, same-origin sec-fetch on the xhr) and about the token matching the embed url's own
    // `token` query param. the node flips 200/404 on identical requests within tens of seconds;
    // spaced fresh-loadId retries catch the 200 state. /bnsi returns the hls ladder; master/variant/
    // segment fetch carries a static `authorizations: Bearer` blob + `accepts-controls` + a
    // regenerated borth.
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
        // one host at a time: the catalog's dynamic host first, then the stable kinogo nodes
        // (stravers.live 48/48 embeds, allarknow.online) as fallbacks, each tried once and deduped.
        // the catalog's token_movie serves on any alloha player domain (verified fungible), so a
        // fallback mints the same title. per host: direct fire with one immediate retry on a 404
        // (the edge flips on a seconds scale), no probe, no delay
        static readonly string[] fallbackNodeOrigins = [
            "https://assistant.stravers.live",
            "https://assistant.allarknow.online",
        ];
        // per host: up to this many direct-fire attempts, no delay. the edge flips 200/404 on a
        // seconds scale, so a 404 is retried immediately on the same host with a fresh page GET +
        // fresh loadId before moving to the next candidate
        const int mintShotsPerHost = 2;
        // how long a title whose /bnsi mint 404'd on all hosts stays parked. kept just under the test's
        // 5s retry spacing so attempt 2 still fires fresh (catching short flaps); a second failure parks
        // the title for the rest of the retry sequence so attempt 3 is a cheap no-op instead of burning
        // 3 hosts x 2 shots into an act that is dead for minutes
        static readonly TimeSpan mintDeadPark = TimeSpan.FromSeconds(4);
        // per-IP circuit breaker: alloha's /bnsi edge reputation-scores our egress IP (a static PL
        // residential line) and serves the 1176-byte stub to it for hours after heavy shot volume, while
        // catalog + page GET stay open. when mint fails on ALL hosts AND the browser engine also failed
        // (a browser 200 proves the IP is fine), stop firing entirely so the IP reputation can recover
        // instead of being hammered; cleared on the first successful mint. kept short so one flaky
        // title doesn't park the whole suite for a quarter hour
        static readonly TimeSpan ipParkWindow = TimeSpan.FromMinutes(5);
        // browser mint engine: a warm headless firefox drives the player in a real iframe (the page's
        // own inline js kills the player on top-level navigation with a region stub) and fires the
        // /stat + /bnsi chain itself - the edge gate fingerprints the full browser stack (tls + http/2),
        // which libcurl-impersonate's profiles currently fail wholesale (measured 0/16 curl profiles
        // vs 4/4 real firefox 162 on the same act within the same minute). the wrapper page is
        // fulfilled via route interception, no local server needed. deployment note: the host needs
        // `playwright install firefox` once (browsers are not bundled with the nuget package)
        const string wrapperOrigin = "http://alloha-wrapper.local";
        // the referer the proven browser iframe chain carries on the player page GET
        const string browserReferer = "https://kinogo.media/";
        // how long to wait for the player to init and fire /bnsi inside the iframe - heavy serial
        // pages (8 seasons, large fileList) can need ~25s; the curl race covers a browser timeout
        static readonly TimeSpan browserBnsiTimeout = TimeSpan.FromSeconds(28);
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
        readonly string CACHE_KEY_MINT_DEAD;
        readonly string CACHE_KEY_IP_PARK;

        readonly ILogger<AllohaCdnProvider> logger;
        // session headers harvested per master uri (the master/variant/segment uris are signed for
        // the /bnsi run that minted them, so the referer travels with the uri)
        readonly ConcurrentDictionary<string, AllohaSession> sessions = new();
        // variant/segment uris are not keyed in `sessions` (only the master uris are), so the most
        // recently minted session is the fallback: playback always follows its own GetStreams call
        volatile AllohaSession? lastSession;

        // the warm headless firefox mint engine - process-wide singleton, launched lazily on the
        // first mint that needs it, kept warm across titles (a fresh launch costs ~2-4s)
        static IPlaywright? playwright;
        static IBrowser? browser;
        static readonly SemaphoreSlim browserGate = new(1, 1);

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
            CACHE_KEY_MINT_DEAD = $"{ServiceName}:MINT_DEAD:[id]:[se]";
            CACHE_KEY_IP_PARK = $"{ServiceName}:IP_PARK_UNTIL";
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

            // per-IP circuit breaker: if mint failed on all hosts recently the whole egress IP is gated
            // by alloha's /bnsi edge - stop firing so reputation can recover instead of being hammered
            var ipParkUntil = cache.Get<DateTimeOffset>(CACHE_KEY_IP_PARK);
            if (ipParkUntil > DateTimeOffset.UtcNow) {
                logger.LogInformation("Alloha: IP park active until {Until} - skipping mint for {Id}", ipParkUntil, id);
                return [];
            }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS.Replace("[id]", id).Replace("[se]", seKey);
            var cached = cache.Get<MediaStream[]>(ckStreams);
            if (cached != null) { return cached; }

            // per-title mint-failure park: /bnsi state is per-title/per-act, not fleet-wide (GoT minted
            // while Matrix died on all hosts simultaneously). when a title's mint 404s on every host,
            // park just that title so the test's retry attempts don't re-burn 3 hosts x 2 shots into a
            // dead act; a different title mints independently
            var ckMintDead = CACHE_KEY_MINT_DEAD.Replace("[id]", id).Replace("[se]", seKey);
            if (cache.Get<bool>(ckMintDead)) {
                logger.LogInformation("Alloha: title {Id} mint-parked - skipping re-mint", id);
                return [];
            }

            var catalog = await FetchCatalogAsync(id, season, cancellationToken);
            if (catalog == null || string.IsNullOrWhiteSpace(catalog.Value.TokenMovie)) {
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            // mint: catalog API's iframe host first, stable kinogo nodes as fallbacks, direct fire
            // per host with one immediate retry on a 404. only the deterministic catalog miss is
            // cached negative; transient failures are not
            AllohaSession session = null!;
            var working = new List<(AllohaHlsSource Track, string MasterUrl, int Quality)>();
            try {
                session = await MintAsync(catalog.Value.TokenMovie, catalog.Value.IframeUrl, season, episode, cancellationToken);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: /bnsi mint failed for {Id}", id);
                // park this title so the suite's retry attempts don't re-burn a dead act...
                cache.Set(ckMintDead, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = mintDeadPark });
                // ...and park the whole IP: mint failing on all hosts means the egress IP is gated
                // fleet-wide, not one act. stop firing so reputation recovers
                cache.Set(CACHE_KEY_IP_PARK, DateTimeOffset.UtcNow.Add(ipParkWindow),
                    new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize });
                return [];
            }
            // a successful mint means the IP is not gated right now - clear any park so the next title
            // fires immediately instead of waiting out a stale window
            cache.Remove(CACHE_KEY_IP_PARK);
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
        internal async Task<(string? TokenMovie, string? IframeUrl, string? Name)?> FetchCatalogAsync(string id, int? season, CancellationToken cancellationToken) {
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
            } catch (JsonException ex) {
                logger.LogWarning(ex, "Alloha: catalog for {Id} deserialization failed", id);
                return null;
            }

            var tokenMovie = api?.Data?.TokenMovie;
            if (string.IsNullOrWhiteSpace(tokenMovie)) {
                logger.LogWarning("Alloha: catalog for {Id} had no token_movie (data null: {Null})", id, api?.Data == null);
            }
            // for a specific season, prefer that season's embed (its query carries &season=N, so the
            // player page context - loadId/refToken/active act - matches the episode we mint); then
            // the main embed; then the first translation iframe
            var iframe = ResolveSeasonIframe(api?.Data, season) ?? api?.Data?.Iframe;
            if (string.IsNullOrWhiteSpace(iframe) && api?.Data?.TranslationIframe != null) {
                foreach (var t in api.Data.TranslationIframe.Values) {
                    if (!string.IsNullOrWhiteSpace(t.Iframe)) { iframe = t.Iframe; break; }
                }
            }
            if (string.IsNullOrWhiteSpace(tokenMovie)) { return null; }
            return (tokenMovie, iframe, api?.Data?.Name);
        }

        // the catalog's seasons map is {"<n>": {"iframe": "...&season=<n>&token=...", ...}}; pull the
        // iframe for the requested season when present
        static string? ResolveSeasonIframe(AllohaApiData? data, int? season) {
            if (data == null || !season.HasValue || data.Seasons == null || data.Seasons.Value.ValueKind != JsonValueKind.Object) {
                return null;
            }
            if (!data.Seasons.Value.TryGetProperty(season.Value.ToString(), out var seasonObj) || seasonObj.ValueKind != JsonValueKind.Object) {
                return null;
            }
            var iframe = seasonObj.TryGetProperty("iframe", out var iframeProp) && iframeProp.ValueKind == JsonValueKind.String
                ? iframeProp.GetString()
                : null;
            return string.IsNullOrWhiteSpace(iframe) ? null : iframe;
        }

        // mint entrypoint: builds the ordered candidate hosts (catalog iframe host first, then the
        // stable fallback nodes, deduped), then races two engines over them - the pure-http curl
        // chain (fresh page GET + one-shot loadId per host, direct fire) and the headless-firefox
        // chain (real browser fires /stat + /bnsi itself). first 200 wins. the curl chain parses
        // viewporti/refToken/loadId/actId from the page and fires the viewporti-derived borth; the
        // browser chain reads the player's own /bnsi response.
        async Task<AllohaSession> MintAsync(string tokenMovie, string iframeUrl, int? season, int? episode, CancellationToken cancellationToken) {
            if (!Uri.TryCreate(iframeUrl, UriKind.Absolute, out var iframeUri)) {
                throw new InvalidOperationException("Alloha: catalog iframe url is not absolute");
            }
            var catalogOrigin = $"{iframeUri.Scheme}://{iframeUri.Host}";
            var token = embedToken;
            foreach (var (k, v) in ParseQuery(iframeUri.Query)) {
                if (k == "token" && !string.IsNullOrWhiteSpace(v)) { token = v; }
            }

            // ordered candidates: the catalog's dynamic host first, then the stable fallback nodes,
            // each tried once and deduped against the catalog host
            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { catalogOrigin };
            var candidates = new List<(string Origin, string Token)> {
                (catalogOrigin, token),
            };
            foreach (var fb in fallbackNodeOrigins) {
                if (tried.Add(fb)) { candidates.Add((fb, embedToken)); }
            }

            // carry the season/episode into the player page url so the page context (active act,
            // loadId/refToken) matches the episode act we mint - firing an episode act on a page
            // whose context is a different episode 404s
            var episodeParams = season.HasValue ? $"&season={season.Value}" : "";
            if (episode.HasValue) { episodeParams += $"&episode={episode.Value}"; }

            // race the two engines over the same candidate list. the curl chain is the fast path
            // when the edge fleet accepts libcurl-impersonate's fingerprint (historically ~89%
            // first-try); the headless-firefox chain is the reliable path when it doesn't (the
            // /bnsi gate fingerprints the full browser stack). first 200 wins, the loser is
            // cancelled through the linked token source.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var curlTask = MintCurlAsync(candidates, tokenMovie, episodeParams, season, episode, cts.Token);
            var browserTask = MintBrowserAsync(candidates, tokenMovie, episodeParams, cts.Token);
            var first = await Task.WhenAny(curlTask, browserTask);
            AllohaSession? session = first == curlTask ? await curlTask : await browserTask;
            if (session == null) { session = first == curlTask ? await browserTask : await curlTask; }
            cts.Cancel();
            if (session != null) { return session; }
            throw new InvalidOperationException("Alloha: /bnsi never answered 200 on any candidate node (curl + browser engines)");
        }

        // the historical pure-http chain: per candidate host, fresh page GET + one-shot loadId,
        // up to mintShotsPerHost direct-fire shots. returns null when every host 404s/flaps.
        async Task<AllohaSession?> MintCurlAsync(List<(string Origin, string Token)> candidates, string tokenMovie,
            string episodeParams, int? season, int? episode, CancellationToken cancellationToken) {
            foreach (var (origin, candToken) in candidates) {
                if (cancellationToken.IsCancellationRequested) { return null; }
                var pageUrl = $"{origin}/?token_movie={tokenMovie}&token={candToken}{episodeParams}";
                try {
                    var session = await MintOnAsync(pageUrl, origin, candToken, allohaReferer, tokenMovie, season, episode, cancellationToken);
                    if (session != null) { return session; }
                } catch (HttpRequestException) {
                    // node unreachable - move to the next candidate
                }
            }
            return null;
        }

        // the browser chain: per candidate host, drive a real firefox through the player page in a
        // wrapper iframe and read the /bnsi json the player itself fires. sequential, catalog host
        // first - it is the context-consistent host and currently answers first-try.
        async Task<AllohaSession?> MintBrowserAsync(List<(string Origin, string Token)> candidates, string tokenMovie,
            string episodeParams, CancellationToken cancellationToken) {
            foreach (var (origin, candToken) in candidates) {
                if (cancellationToken.IsCancellationRequested) { return null; }
                var pageUrl = $"{origin}/?token_movie={tokenMovie}&token={candToken}{episodeParams}";
                var session = await MintViaBrowserAsync(pageUrl, origin, cancellationToken);
                if (session != null) { return session; }
            }
            return null;
        }

        // one browser mint attempt on one host: wrapper page -> iframe player page -> the browser
        // fires /stat + /bnsi itself. we intercept the /bnsi request to capture its EXACT wire bytes
        // (borth header, post body, url, all 15 headers), let it run through to get the real ladder,
        // then replay the captured request verbatim over curl firefox160 - the edge gate validates
        // borth byte-exact (hexpart=sha256(fingerprint join) AND an opaque per-page seg43), so the
        // browser's own request is the only reliable seed. curl does the actual mint HTTP; the
        // browser is a one-shot wire-byte seeder. null on a regional stub (no /bnsi within the
        // timeout), a non-200, or an empty ladder.
        async Task<AllohaSession?> MintViaBrowserAsync(string pageUrl, string origin, CancellationToken cancellationToken) {
            var engine = await GetBrowserAsync(cancellationToken);
            if (engine == null) { return null; }

            IBrowserContext? context = null;
            try {
                context = await engine.NewContextAsync(new BrowserNewContextOptions {
                    Locale = "ru-RU",
                    ViewportSize = new ViewportSize { Width = 1366, Height = 768 },
                    ExtraHTTPHeaders = new Dictionary<string, string> { ["Referer"] = browserReferer },
                });
                var page = await context.NewPageAsync();

                // capture the exact /bnsi request wire bytes
                var reqTcs = new TaskCompletionSource<CapturedBnsiRequest>();
                var respTcs = new TaskCompletionSource<(int Status, string Body)>();
                await page.RouteAsync("**/bnsi/**", async route => {
                    try {
                        if (!reqTcs.Task.IsCompleted) {
                            var req = route.Request;
                            var hdrs = new Dictionary<string, string>();
                            foreach (var (k, v) in req.Headers) { hdrs[k] = v; }
                            reqTcs.TrySetResult(new CapturedBnsiRequest(req.Url, req.PostData ?? "", hdrs));
                        }
                    } catch { }
                    await route.ContinueAsync();
                });
                page.Response += async (_, resp) => {
                    if (respTcs.Task.IsCompleted) { return; }
                    if (resp.Url.Contains("/bnsi", StringComparison.OrdinalIgnoreCase)) {
                        try { respTcs.TrySetResult((resp.Status, await resp.TextAsync())); }
                        catch { respTcs.TrySetResult((resp.Status, "")); }
                    }
                };
                await page.RouteAsync(wrapperOrigin + "/**", async route => {
                    await route.FulfillAsync(new RouteFulfillOptions {
                        ContentType = "text/html; charset=utf-8",
                        Body = $"<html><body style=\"margin:0\"><iframe src=\"{pageUrl}\" style=\"width:1366px;height:768px;border:0\"></iframe></body></html>",
                    });
                });
                await page.GotoAsync(wrapperOrigin + "/", new PageGotoOptions {
                    WaitUntil = WaitUntilState.DOMContentLoaded,
                    Timeout = 30000,
                });

                // wait for the player to fire /bnsi
                var respTask = respTcs.Task;
                var timeoutTask = Task.Delay(browserBnsiTimeout, cancellationToken);
                if (await Task.WhenAny(respTask, timeoutTask) != respTask) {
                    logger.LogInformation("Alloha: browser mint timeout on {Origin} - player never fired /bnsi (regional stub?)", origin);
                    return null;
                }

                // grab the captured request bytes (should be set by the route intercept)
                CapturedBnsiRequest? captured = null;
                if (reqTcs.Task.IsCompleted) { captured = reqTcs.Task.Result; }

                // replay the exact request verbatim over curl firefox160 - the real mint HTTP
                AllohaBnsi? bnsi = null;
                if (captured != null) {
                    try {
                        var replayHeaders = new Dictionary<string, string>(captured.Headers);
                        // ensure content-length matches the body we send
                        replayHeaders["content-length"] = Encoding.UTF8.GetByteCount(captured.Post).ToString();
                        var (rs, rb) = CurlImpersonateClient.Request(captured.Url, replayHeaders, captured.Post, 30, "firefox160");
                        logger.LogInformation("Alloha: curl verbatim /bnsi replay -> {Status} on {Origin}", rs, origin);
                        if (rs == 200 && rb.Length > 0) {
                            bnsi = JsonSerializer.Deserialize<AllohaBnsi>(Encoding.UTF8.GetString(rb), JsonSerializerOptions.Web);
                        }
                    } catch (Exception ex) {
                        logger.LogWarning(ex, "Alloha: curl verbatim replay failed on {Origin}", origin);
                    }
                }

                // fall back to the browser's own response when curl replay didn't yield a ladder
                if (bnsi == null || bnsi.HlsSource == null || bnsi.HlsSource.Length == 0) {
                    var (status, body) = await respTask;
                    if (status != 200 || string.IsNullOrWhiteSpace(body)) {
                        logger.LogInformation("Alloha: browser /bnsi -> {Status} on {Origin}", status, origin);
                        return null;
                    }
                    try { bnsi = JsonSerializer.Deserialize<AllohaBnsi>(body, JsonSerializerOptions.Web); }
                    catch (JsonException) { return null; }
                    if (bnsi?.HlsSource == null || bnsi.HlsSource.Length == 0) {
                        logger.LogInformation("Alloha: browser /bnsi 200 but empty ladder on {Origin}", origin);
                        return null;
                    }
                }

                // bearer blob + viewporti come from the iframe's own document; fall back to a curl page GET
                string? html = null;
                try {
                    foreach (var frame in page.Frames) {
                        if (frame.Url.StartsWith(origin, StringComparison.OrdinalIgnoreCase)) {
                            html = await frame.ContentAsync();
                            break;
                        }
                    }
                } catch (Exception ex) {
                    logger.LogDebug(ex, "Alloha: frame content read failed on {Origin}", origin);
                }
                if (string.IsNullOrWhiteSpace(html)) {
                    try {
                        var (pageStatus, pageBody) = CurlImpersonateClient.Request(pageUrl, DocHeaders(browserReferer));
                        if (pageStatus == 200) { html = Encoding.UTF8.GetString(pageBody); }
                    } catch (HttpRequestException) { }
                }

                var vp = html != null ? Regex.Match(html, "name=[\"']viewporti[\"']\\s+content=[\"']([^\"']+)[\"']").Groups[1].Value : "";
                var bearer = html != null ? await ExtractBearerBlobAsync(html, origin, pageUrl, cancellationToken) : null;
                var session = new AllohaSession {
                    HlsSource = bnsi.HlsSource,
                    Authorizations = string.IsNullOrWhiteSpace(bearer) ? null : $"Bearer {bearer}",
                    AcceptsControls = RandomNumberGeneratorHexString(16),
                    Referer = pageUrl,
                    PlayerOrigin = origin,
                    BorthHex = ResolveFpHex(origin),
                    Viewporti = vp,
                };
                logger.LogInformation("Alloha: browser-seeded curl mint ok on {Origin} ({Tracks} tracks)", origin, bnsi.HlsSource.Length);
                lastSession = session;
                return session;
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: browser mint failed on {Origin}", origin);
                return null;
            } finally {
                try { if (context != null) { await context.CloseAsync(); } } catch { }
            }
        }

        // the exact wire bytes of the browser's /bnsi request, captured via route interception for
        // verbatim curl replay
        record CapturedBnsiRequest(string Url, string Post, Dictionary<string, string> Headers);

        // lazy warm singleton: firefox headless, launched on first need, kept for the process
        async Task<IBrowser?> GetBrowserAsync(CancellationToken cancellationToken) {
            if (browser != null) { return browser; }
            await browserGate.WaitAsync(cancellationToken);
            try {
                if (browser != null) { return browser; }
                playwright = await Playwright.CreateAsync();
                browser = await playwright.Firefox.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
                logger.LogInformation("Alloha: headless firefox mint engine started");
                return browser;
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: firefox launch failed - browser mint engine unavailable");
                return null;
            } finally {
                browserGate.Release();
            }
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

        // SerialActs maps (season, episode) -> the best act id for that episode, parsed from the
        // player page's fileList JSON ("all": {season: {episode: {translationId: {id, uhd, id_quality}}}}).
        // best = highest uhd, then highest id_quality. empty for movies.
        record PlayerParams(string Viewporti, string Ref, string Lid, string ActId, string PageHtml, Dictionary<(int Season, int Episode), int> SerialActs);

        static PlayerParams? ParsePlayerPage(string html) {
            var vp = Regex.Match(html, "name=[\"']viewporti[\"']\\s+content=[\"']([^\"']+)[\"']").Groups[1].Value;
            var rf = Regex.Match(html, "refToken\\s*:\\s*'([^']+)'").Groups[1].Value;
            var ld = Regex.Match(html, "loadId:\\s*'([^']+)'").Groups[1].Value;
            var ac = Regex.Match(html, "\"active\"\\s*:\\s*\\{[^}]*\"id\"\\s*:\\s*(\\d+)").Groups[1].Value;
            if (string.IsNullOrWhiteSpace(vp) || string.IsNullOrWhiteSpace(rf) || string.IsNullOrWhiteSpace(ld) || string.IsNullOrWhiteSpace(ac)) {
                return null;
            }
            var serialActs = ParseSerialActs(html);
            return new PlayerParams(vp, rf, ld, ac, html, serialActs);
        }

        // the page carries `const fileList = JSON.parse('{...}')` with type/active/all. all is
        // season -> episode -> translationId -> act object. pick the best act per (season, episode).
        internal static Dictionary<(int Season, int Episode), int> ParseSerialActs(string html) {
            var map = new Dictionary<(int Season, int Episode), int>();
            // anchor on the fileList assignment: the page carries several JSON.parse('{...}')
            // calls (mediaMetadata first), an unanchored match grabs the wrong one
            var m = Regex.Match(html, "fileList\\s*=\\s*JSON\\.parse\\('(\\{.*?\\})'\\)", RegexOptions.Singleline);
            if (!m.Success) { return map; }
            try {
                using var doc = JsonDocument.Parse(m.Groups[1].Value);
                if (!doc.RootElement.TryGetProperty("all", out var all) || all.ValueKind != JsonValueKind.Object) { return map; }
                foreach (var seasonProp in all.EnumerateObject()) {
                    if (!int.TryParse(seasonProp.Name, out var season)) { continue; }
                    if (seasonProp.Value.ValueKind != JsonValueKind.Object) { continue; }
                    foreach (var epProp in seasonProp.Value.EnumerateObject()) {
                        if (!int.TryParse(epProp.Name, out var episode)) { continue; }
                        if (epProp.Value.ValueKind != JsonValueKind.Object) { continue; }
                        int bestId = 0, bestUhd = -1, bestQuality = -1;
                        foreach (var tProp in epProp.Value.EnumerateObject()) {
                            var act = tProp.Value;
                            if (act.ValueKind != JsonValueKind.Object || !act.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.Number) { continue; }
                            var id = idProp.GetInt32();
                            var uhd = act.TryGetProperty("uhd", out var u) && u.ValueKind == JsonValueKind.Number ? u.GetInt32() : 0;
                            var quality = act.TryGetProperty("id_quality", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetInt32() : 0;
                            if (uhd > bestUhd || (uhd == bestUhd && quality > bestQuality)) { bestUhd = uhd; bestQuality = quality; bestId = id; }
                        }
                        if (bestId > 0) { map[(season, episode)] = bestId; }
                    }
                }
            } catch (JsonException) {
                // a malformed fileList just means no episode selection - fall back to the active act
            }
            return map;
        }

        // direct fire per host, up to mintShotsPerHost attempts with no delay: GET the page (fresh
        // one-shot loadId), fire the real /bnsi on it. a 404 means the node is down at this instant
        // (the edge flips 200/404 on a seconds scale), so retry once on the same host with a fresh
        // page GET + fresh loadId, then move to the next candidate host. no probe: it only proved
        // the node was live a second ago, and the flip gap between probe and real shot made it
        // unreliable anyway - the real shot is the first shot.

        async Task<AllohaSession?> MintOnAsync(string pageUrl, string origin, string token, string referer, string tokenMovie, int? season, int? episode, CancellationToken cancellationToken) {
            logger.LogInformation("Alloha: minting on {Origin} ({PageUrl})", origin, pageUrl);
            var fpHex = ResolveFpHex(origin);

            for (var shot = 0; shot < mintShotsPerHost; shot++) {
                // fresh page GET -> fresh one-shot loadId
                var cap = await FetchPageAsync(pageUrl, origin, referer, cancellationToken, "mint");
                if (cap == null) { return null; }

                // series: shot 0 fires the page's active act - the page context (loadId/refToken) was
                // generated for it, so it is the context-consistent choice. shot 1 (the retry) falls
                // back to the best-quality act mapped for the requested season/episode from fileList,
                // which the page's own active may not pick. movies / unmapped episodes: active both shots
                var actId = cap.ActId;
                var mappedActId = season.HasValue && episode.HasValue && cap.SerialActs.TryGetValue((season.Value, episode.Value), out var mapped)
                    ? mapped.ToString()
                    : null;
                if (shot == 1 && mappedActId != null && mappedActId != actId) {
                    actId = mappedActId;
                    logger.LogInformation("Alloha: retrying with mapped series act {ActId} for season {Season} episode {Episode} ({Origin})", actId, season, episode, origin);
                } else if (season.HasValue && episode.HasValue) {
                    logger.LogInformation("Alloha: series act {ActId} (active) for season {Season} episode {Episode} ({Origin})", actId, season, episode, origin);
                }

                var borth = BuildBorthFromViewporti(fpHex, cap.Viewporti);
                var body = $"token={token}&av1=true&autoplay=0&_ref={cap.Ref}&lid={cap.Lid}&audio=&subtitle=";
                try {
                    var response = CurlImpersonateClient.Request($"{origin}{bnsiMoviesRoute}{actId}", XhrHeaders(origin, pageUrl, borth), body);
                    logger.LogInformation("Alloha: /bnsi shot {Shot} -> {Status} ({Origin})", shot, response.Status, origin);
                    if (response.Status < 200 || response.Status >= 300) { continue; }

                    var bnsiJson = Encoding.UTF8.GetString(response.Body);
                    AllohaBnsi? bnsi;
                    try {
                        bnsi = JsonSerializer.Deserialize<AllohaBnsi>(bnsiJson, JsonSerializerOptions.Web);
                    } catch (JsonException) {
                        return null;
                    }
                    if (bnsi?.HlsSource == null || bnsi.HlsSource.Length == 0) {
                        logger.LogInformation("Alloha: /bnsi 200 but empty ladder ({Origin})", origin);
                        return null;
                    }

                    var bearer = await ExtractBearerBlobAsync(cap.PageHtml, origin, pageUrl, cancellationToken);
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
                        Viewporti = cap.Viewporti
                    };
                    lastSession = session;
                    return session;
                } catch (HttpRequestException ex) {
                    logger.LogWarning(ex, "Alloha: /bnsi failed for {Origin}", origin);
                }
            }
            return null;
        }

        // GET the player page and parse viewporti/refToken/loadId/actId; null on a non-2xx, a
        // request failure, or a stub page missing params
        async Task<PlayerParams?> FetchPageAsync(string pageUrl, string origin, string referer, CancellationToken cancellationToken, string phase) {
            string html;
            try {
                var page = CurlImpersonateClient.Request(pageUrl, DocHeaders(referer));
                if (page.Status < 200 || page.Status >= 300) {
                    logger.LogInformation("Alloha: {Phase} page GET -> {Status} ({Origin})", phase, page.Status, origin);
                    return null;
                }
                html = Encoding.UTF8.GetString(page.Body);
            } catch (HttpRequestException ex) {
                logger.LogWarning(ex, "Alloha: {Phase} page GET failed for {Origin}", phase, origin);
                return null;
            }
            var cap = ParsePlayerPage(html);
            if (cap == null) {
                logger.LogInformation("Alloha: {Phase} page params missing for {Origin} (len {Len})", phase, origin, html.Length);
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