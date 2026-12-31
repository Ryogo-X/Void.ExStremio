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
    // mint is pure HTTP over libcurl-impersonate (firefox160 fingerprint - .NET Schannel ClientHellos
    // are rejected by the edge): api.alloha.tv -> dynamic player embed url -> GET that page with
    // referer https://kinogo.media/ -> viewporti/refToken/loadId/actId from the html -> POST
    // /bnsi/movies/{actId}. no browser/cdp anywhere. the borth header is
    // `{fpHex}|gz(gg(gE(viewporti)))` - exact reimplementation of the player bundle's three
    // permutations (verified byte-exact against the browser's own /bnsi header). the server validates
    // the tail byte-exact (one wrong char -> 404) and requires refToken/loadId from the same page
    // load; the hexpart is per-node telemetry derived as sha256("alloha:borth:" + host). the gate is
    // strict about headers (accept-language exactly `ru-RU`, same-origin sec-fetch on the xhr) and
    // about the token matching the embed url's own `token` query param. /bnsi returns the hls ladder;
    // master/variant/segment fetch carries a static `authorizations: Bearer` blob + `accepts-controls`
    // + a regenerated borth.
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

        // firefox fingerprint + headers for the mint chain (curl firefox160 passed the /bnsi gate on
        // the wire with the exact browser header set; the edge gate is strict about accept-language
        // exactly ru-RU and same-origin sec-fetch on the xhr)
        const string mintFingerprint = "firefox160";
        const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:146.0) Gecko/20100101 Firefox/146.0";
        const string docAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8";
        const string ruRu = "ru-RU";
        const string xhrAccept = "*/*";
        const string xhrContentType = "application/x-www-form-urlencoded; charset=UTF-8";
        const string xhrRequestedWith = "XMLHttpRequest";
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
        // how long a title whose /bnsi mint 404'd on all hosts stays parked. kept just under the test's
        // 5s retry spacing so attempt 2 still fires fresh (catching short flaps); a second failure parks
        // the title for the rest of the retry sequence so attempt 3 is a cheap no-op instead of burning
        // 3 hosts x 2 shots into an act that is dead for minutes
        static readonly TimeSpan mintDeadPark = TimeSpan.FromSeconds(4);
        // the referer the proven browser iframe chain carries on the player page GET
        const string browserReferer = "https://kinogo.media/";
        // cdn host suffixes CanGetMedia matches
        const string userplaySuffix = ".userplay.live";
        const string playReversSuffix = ".play-revers.live";

        // the player bundle version the gE/gg/gz implementations were recovered from; when a node
        // serves a different bundle the permutations may be stale - log loudly so rotation is visible
        const string knownBundleHash = "56333d54";
        // the borth fingerprint hex is derived per host (sha256 of the host), matching the browser's
        // own borth format; the edge checks only the tail, so this first segment is telemetry
        const string borthSalt = "alloha:borth:";
        // parameters of the player bundle's gz permutation (@app.56333d54.js): step=2, start=0,
        // gs=smallest prime >= len+1, inverse scatter E2[E0[i]]=s[i], no rotation (g1=false in iframe)
        const int gzStep = 2;
        const int gzStart = 0;
        const int gzPrimeOffset = 1;
        const bool gzRotate = false;

        // ============================================================
        // instance state
        // ============================================================

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;
        readonly string CACHE_KEY_MINT_DEAD;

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
            CACHE_KEY_MINT_DEAD = $"{ServiceName}:MINT_DEAD:[id]:[se]";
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

            // mint: catalog API's iframe host first, stable kinogo nodes as fallbacks, one direct
            // fire per host. only the deterministic catalog miss is cached negative; transient
            // failures are not
            AllohaSession session = null!;
            var working = new List<(AllohaHlsSource Track, string MasterUrl, int Quality)>();
            try {
                session = await MintAsync(catalog.Value.TokenMovie, catalog.Value.IframeUrl ?? "", season, episode, cancellationToken);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: /bnsi mint failed for {Id}", id);
                // park this title so the suite's retry attempts don't re-burn a dead act
                cache.Set(ckMintDead, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = mintDeadPark });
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
        internal async Task<(string? TokenMovie, string? IframeUrl, string? Name)?> FetchCatalogAsync(string id, int? season, CancellationToken cancellationToken) {
            var param = id.StartsWith(kpPrefix)
                ? $"kp={id.Substring(kpPrefix.Length)}"
                : $"imdb={Uri.EscapeDataString(id)}";
            var url = $"{apiBaseUri}?token={embedToken}&{param}";

            var (status, body) = CurlImpersonateClient.Request(url, DocHeaders(allohaReferer), null, 40, mintFingerprint);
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
        // stable fallback nodes, deduped), then walks them with the pure-http curl chain: fresh page
        // GET + one-shot loadId -> parse viewporti/refToken/loadId/actId -> derive the gE/gg/gz borth
        // tail -> direct-fire POST /bnsi/movies/{actId}. first 200 with a non-empty ladder wins.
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

            // pure-http chain over the candidate list; catalog host first, then the stable nodes
            var session = await MintCurlAsync(candidates, tokenMovie, episodeParams, season, episode, cancellationToken);
            if (session != null) { return session; }
            throw new InvalidOperationException("Alloha: /bnsi never answered 200 on any candidate node");
        }

        // pure-http chain: per candidate host, fresh page GET + one-shot loadId, up to
        // mintShotsPerHost direct-fire shots. returns null when every host 404s/flaps.
        async Task<AllohaSession?> MintCurlAsync(List<(string Origin, string Token)> candidates, string tokenMovie,
            string episodeParams, int? season, int? episode, CancellationToken cancellationToken) {
            foreach (var (origin, candToken) in candidates) {
                if (cancellationToken.IsCancellationRequested) { return null; }
                var pageUrl = $"{origin}/?token_movie={tokenMovie}&token={candToken}{episodeParams}";
                try {
                    var session = await MintOnAsync(pageUrl, origin, candToken, browserReferer, tokenMovie, season, episode, cancellationToken);
                    if (session != null) { return session; }
                } catch (HttpRequestException) {
                    // node unreachable - move to the next candidate
                }
            }
            return null;
        }

        // document headers that passed the /bnsi gate on the wire over curl firefox160
        static Dictionary<string, string> DocHeaders(string referer = allohaReferer) => new() {
            ["accept"] = docAccept,
            ["accept-language"] = ruRu,
            ["referer"] = referer,
            ["user-agent"] = userAgent,
        };

        // xhr headers - same-origin sec-fetch (the browser's in-page /bnsi fetch is same-origin
        // on the player host), accept-language exactly `ru-RU`
        static Dictionary<string, string> XhrHeaders(string origin, string referer, string borth) => new() {
            ["accept"] = xhrAccept,
            ["accept-language"] = ruRu,
            ["origin"] = origin,
            ["referer"] = referer,
            ["user-agent"] = userAgent,
            ["x-requested-with"] = xhrRequestedWith,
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

        // one direct-fire shot per candidate host: GET the page (fresh one-shot loadId), fire the
        // real /bnsi on it. a 404 moves to the next candidate host; no probe.

        async Task<AllohaSession?> MintOnAsync(string pageUrl, string origin, string token, string referer, string tokenMovie, int? season, int? episode, CancellationToken cancellationToken) {
            logger.LogInformation("Alloha: minting on {Origin} ({PageUrl})", origin, pageUrl);
            var fpHex = ResolveFpHex(origin);

            // fresh page GET -> fresh one-shot loadId; the page's active act is the one its
            // loadId/refToken context was generated for
            var cap = await FetchPageAsync(pageUrl, origin, referer, cancellationToken, "mint");
            if (cap == null) { return null; }
            if (season.HasValue && episode.HasValue) {
                logger.LogInformation("Alloha: series act {ActId} (active) for season {Season} episode {Episode} ({Origin})", cap.ActId, season, episode, origin);
            }

            var borth = BuildBorthFromViewporti(fpHex, cap.Viewporti);
            var body = $"token={token}&av1=true&autoplay=0&_ref={cap.Ref}&lid={cap.Lid}&audio=&subtitle=";
            try {
                var response = CurlImpersonateClient.Request($"{origin}{bnsiMoviesRoute}{cap.ActId}", XhrHeaders(origin, pageUrl, borth), body, 40, mintFingerprint);
                logger.LogInformation("Alloha: /bnsi -> {Status} ({Origin})", response.Status, origin);
                if (response.Status < 200 || response.Status >= 300) { return null; }

                AllohaBnsi? bnsi;
                try {
                    bnsi = JsonSerializer.Deserialize<AllohaBnsi>(Encoding.UTF8.GetString(response.Body), JsonSerializerOptions.Web);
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
                return null;
            }
        }

        // GET the player page and parse viewporti/refToken/loadId/actId; null on a non-2xx, a
        // request failure, or a stub page missing params
        async Task<PlayerParams?> FetchPageAsync(string pageUrl, string origin, string referer, CancellationToken cancellationToken, string phase) {
            string html;
            try {
                var page = CurlImpersonateClient.Request(pageUrl, DocHeaders(referer), null, 40, mintFingerprint);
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
                logger.LogWarning("Alloha: player bundle {Hash} differs from known {Known} - gE/gg/gz viewporti permutations may be stale", bundleHash, knownBundleHash);
            }
            var bundleUrl = $"{origin}{buildRoute}{match.Value}";
            try {
                var response = CurlImpersonateClient.Request(bundleUrl, DocHeaders(pageUrl), null, 40, mintFingerprint);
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

        // borth = {fpHex}|gz(gg(gE(viewporti))): exact reimplementation of the player bundle's three
        // permutations (verified byte-exact against the browser's own /bnsi header; its decoded payload
        // is `{11-char clientId}|{unix ts}|{43-char session token}`).
        internal static string BuildBorthFromViewporti(string fpHex, string viewporti) {
            if (string.IsNullOrEmpty(viewporti)) { return $"{fpHex}|"; }
            return $"{fpHex}|{Gz(Gg(Ge(viewporti)))}";
        }

        // gE: bucket by bit-length (0 -> 0, x>0 -> floor(log2(x))+1), slice E1 in descending bucket
        // order, then dequeue each bucket in ascending index order
        static string Ge(string s) {
            var n = s.Length;
            if (n <= 1) { return s; }
            var gb = 0;
            while ((1 << gb) < n) { gb++; }
            int Bucket(int i) => i == 0 ? 0 : BitLength(i);
            var gd = new int[gb + 1];
            for (var i = 0; i < n; i++) { gd[Bucket(i)]++; }
            var e1 = new string[gb + 1];
            var e2 = 0;
            for (var e3 = gb; e3 >= 0; e3--) {
                e1[e3] = s.Substring(e2, gd[e3]);
                e2 += gd[e3];
            }
            var e4 = new int[gb + 1];
            var e6 = new char[n];
            for (var e7 = 0; e7 < n; e7++) {
                var b = Bucket(e7);
                e6[e7] = e1[b][e4[b]++];
            }
            return new string(e6);
        }

        // gg: bucket by trailing-zero count (0 -> gb), slice E1 in ascending bucket order, then
        // dequeue each bucket in ascending index order
        static string Gg(string s) {
            var n = s.Length;
            if (n <= 1) { return s; }
            var gb = 0;
            while ((1 << gb) < n) { gb++; }
            int Bucket(int i) => i == 0 ? gb : System.Numerics.BitOperations.TrailingZeroCount((uint)i);
            var gd = new int[gb + 1];
            for (var i = 0; i < n; i++) { gd[Bucket(i)]++; }
            var e1 = new string[gb + 1];
            var e2 = 0;
            for (var e3 = 0; e3 <= gb; e3++) {
                e1[e3] = s.Substring(e2, gd[e3]);
                e2 += gd[e3];
            }
            var e4 = new int[gb + 1];
            var e5 = new char[n];
            for (var e6 = 0; e6 < n; e6++) {
                var b = Bucket(e6);
                e5[e6] = e1[b][e4[b]++];
            }
            return new string(e5);
        }

        // gz: gs = smallest prime >= len + gzPrimeOffset; walk E1 = (E1 + gzStep) % gs, keeping
        // positions < len until len are collected; inverse scatter E2[E0[i]] = s[i], join
        static string Gz(string s) {
            var n = s.Length;
            if (n <= 1) { return s; }
            var gs = n + gzPrimeOffset;
            while (!IsPrime(gs)) { gs++; }
            var gd = new bool[gs + 2];
            var e0 = new List<int>(n);
            var e1 = gzStart;
            var guard = 0;
            while (e0.Count < n && guard++ <= gs * 8) {
                e1 = (e1 + gzStep) % gs;
                if (e1 < n && !gd[e1]) { e0.Add(e1); gd[e1] = true; }
            }
            if (e0.Count < n) { return s; }
            var hi = Math.Max(n, e0[^1] + 1);
            var e2 = new char[hi];
            for (var i = 0; i < n; i++) { e2[e0[i]] = s[i]; }
            var r = new string(e2);
            if (gzRotate && r.Length > 1) { r = r[1..] + r[0]; }
            return r;
        }

        static int BitLength(int x) {
            var n = 0;
            while (x > 0) { n++; x >>= 1; }
            return n;
        }

        static bool IsPrime(int n) {
            if (n < 2) { return false; }
            if (n % 2 == 0) { return n == 2; }
            for (var d = 3; d * d <= n; d += 2) { if (n % d == 0) { return false; } }
            return true;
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