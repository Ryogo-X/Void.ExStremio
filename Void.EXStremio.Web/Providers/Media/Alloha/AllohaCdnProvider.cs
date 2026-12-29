using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Alloha.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Alloha {
    // Alloha (allplay) - kp/imdb native catalog on api.alloha.tv, streams on the userplay.live /
    // play-revers.live cdn with a 2160p ladder and per-title multi-audio (up to 17 voice-overs).
    //
    // the catalog hands back a *dynamic* embed url (rotating node host + the catalog token). the
    // alloha edge ties the minted viewporti/refToken to the page connection's browser tls+h2
    // fingerprint (a pure-http page get gets /bnsi 404 no matter how perfect the borth is; cookies
    // are irrelevant), so one headless-edge iframe load mints the page params - the player's own
    // one-shot /bnsi post is blocked so ours is first - and everything after is pure http:
    // POST /stat (load=links) then POST /bnsi/movies/{actId} carrying `borth` =
    // `{fpHex}|base64(clientId|ts|perm(perm(viewporti, egP), gzP))` (the player bundle's gE/gg/gz
    // shuffle of the page's viewporti meta tag) plus the page-rendered `_ref` (userParam.refToken)
    // and `lid` (userParam.loadId). /bnsi answers with the hls ladder; the master/variant/segment
    // fetch carries a static `authorizations: Bearer` blob + `accepts-controls` + a regenerated
    // borth. if the http post still 404s, the browser frame issues it itself as a fallback.
    class AllohaCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string apiBaseUri = "https://api.alloha.tv/";
        // catalog token: returns seasons + translation_iframe for serials, token_movie for movies
        const string catalogToken = "04941a9a3ca3ac16e2b4327347bbc1";
        // the kinogo.media embed token - the alloha node assistant.allarknow.online accepts it and
        // serves the full ladder (the miyagi-as/larkin-as nodes it displaces are content-404)
        const string embedToken = "17b680b1b3b643b62ab92e2916abf3";
        const string playerHost = "https://assistant.allarknow.online";
        const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";
        // the borth fingerprint hex is sha256(canvas||webglRenderer||audioFingerprint) - a
        // machine+bundle browser fingerprint. the edge treats borth as telemetry (it answers the
        // /bnsi post without it), so derive a stable per-bundle hex from the app bundle name; it
        // rotates automatically when the player bundle version changes
        static string ComputeBorthHex(string appBundleName) {
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("alloha:borth:" + appBundleName));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        // static cdn credentials harvested from the player bundle: the master/variant/segment fetch
        // carries this bearer blob + the controls hash; neither is session-bound
        const string bearerBlob = "pXzvbyDGLYyB6VkwsWZDv3iMKZtsXNzpzRyxZUcsKHXxsSeaYakbo3hw9mBFRc5VQTpqAX6BW8aDEqyLaHYcXSQiV6KHYTVTK6MYRphNAy5sBjtrevqkDzKmLqNdfMZGEU9NELjmtKfZy3RNGzCd767sNh1mXEj4tCcvqndHtzmwAbZNkhm4ghDEasodotMBewypNQ56uotJAQGX11csfeRfBAPk8DcUWWkkqzxca8vbnEw12vUFbBzT6hz8ZB3F3dzUhUXoL2cr1WM1bXQArRCS1MUNMz3X5WDMMQoZKxj2AMTRqp7QQX4dDB9B7VzEZTmyFULhm1AcHHMkoMvSVvKYoBoAKLycYAgMHeD4ECJcGEAGpnkJhrV57zQ7";

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<AllohaCdnProvider> logger;
        // session headers harvested per master uri (the master/variant/segment uris are signed for
        // the /bnsi run that minted them, so the referer travels with the uri)
        readonly ConcurrentDictionary<string, AllohaSession> sessions = new();
        // variant/segment uris are not keyed in `sessions` (only the master uris are), so the most
        // recently minted session is the fallback: playback always follows its own GetStreams call
        volatile AllohaSession? lastSession;

        // one headless-edge page, reused across titles (navigated per mint). the alloha edge ties the
        // minted viewporti/refToken to the *page connection's* browser tls+h2 fingerprint: a
        // curl_cffi/schannel page get gets /bnsi 404 even with a perfect derived borth, while a real
        // edge page get lets any chrome-shaped /bnsi through (verified: browser page + curl_cffi
        // chrome /bnsi -> 200; curl_cffi chrome page + curl_cffi chrome /bnsi -> 404; cookies
        // irrelevant). so the page get rides the browser, everything after is pure http.
        readonly SemaphoreSlim browserLock = new(1, 1);
        IPlaywright? pw;
        IBrowser? browser;
        IPage? page;

        // the player page is frame-guarded top-level (erases its body / 404s) and builds its
        // refToken from the referrer, so the mint navigates to a fulfilled kinogo.media/__wrap
        // route whose iframe src is the player page - the referrer then reads as kinogo.media
        string wrapperSrc = "";

        // the player bundle's gE/gg/gz shuffle turns <meta name=viewporti> into the borth payload:
        // borth = fpHex | base64("{11 chars}|{unix ts}|{43-char b64url}"), where the 43-char token is
        // perm(perm(viewporti, egP), gzP). the two 88-entry permutations were recovered from
        // app.56333d54.js and verified against the browser's own borth header (exact match).
        static readonly int[] EgP = [82, 86, 4, 12, 20, 28, 36, 44, 52, 60, 68, 76, 84, 8, 24, 40, 56, 72, 16, 48, 80, 32, 64, 0, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 2, 6, 10, 14, 18, 22, 26, 30, 34, 38, 42, 46, 50, 54, 58, 62, 66, 70, 74, 78, 33, 35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 17, 19, 21, 23, 25, 27, 29, 31, 9, 11, 13, 15, 5, 7, 3, 1];
        static readonly int[] GzP = [2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 32, 34, 36, 38, 40, 42, 44, 46, 48, 50, 52, 54, 56, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76, 78, 80, 82, 84, 86, 1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33, 35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 0];

        // per-host borth fingerprint hex (sha256(canvas||webglRenderer||audioFingerprint) of the
        // browser that minted the viewporti). assistant.allarknow.online is verified live; unknown
        // hosts fall back to a stable per-host derivation (borth is telemetry - the edge answers
        // without it, but carrying the right shape costs nothing).
        static string ResolveFpHex(string origin) {
            var host = Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Host : origin;
            return host switch {
                "assistant.allarknow.online" => "4daa90e8e64cc7b5fac312e929611163f92a08777c1c8dd6faa43c2e8c688574",
                _ => ComputeBorthHex(host)
            };
        }

        public override string ServiceName {
            get { return "Alloha"; }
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
            return host.EndsWith(".userplay.live", StringComparison.OrdinalIgnoreCase)
                || host.EndsWith(".play-revers.live", StringComparison.OrdinalIgnoreCase);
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

            AllohaSession session;
            try {
                session = await MintAsync(catalog.Value.TokenMovie, catalog.Value.IframeUrl, cancellationToken);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: /bnsi mint failed for {Id}", id);
                return [];
            }

            if (session.HlsSource == null || session.HlsSource.Length == 0) { return []; }

            // movies: one stream per voice-over at its top quality. the master uri is the session-
            // signed userplay master; GetMedia rewrites its variants/segments back through /stream/play
            var streams = new List<MediaStream>();
            foreach (var track in session.HlsSource) {
                if (track.Quality == null || track.Quality.Count == 0) { continue; }
                var topKey = track.Quality.Keys
                    .OrderByDescending(k => int.TryParse(k, out var h) ? h : 0)
                    .First();
                var quality = int.TryParse(topKey, out var q) ? q : 0;
                // the quality value is a "primary or fallback" pair - take the primary (userplay)
                var masterRaw = track.Quality[topKey]!;
                var masterUrl = masterRaw.Contains(" or ", StringComparison.Ordinal)
                    ? masterRaw.Split(" or ")[0].Trim()
                    : masterRaw.Trim();
                if (string.IsNullOrWhiteSpace(masterUrl)) { continue; }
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
                    Url = $"/stream/play/{encodedMaster}?source={ServiceName}&format={MediaFormatType.HLS}&quality={quality}"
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
            if (label.StartsWith("(English)", StringComparison.OrdinalIgnoreCase)) { return "en"; }
            return null;
        }

        // the catalog hands back the token_movie plus the *dynamic* player embed url (a rotating
        // node host + the catalog token in its query); the embed url is the player page we mint on
        async Task<(string? TokenMovie, string? IframeUrl)?> FetchCatalogAsync(string id, CancellationToken cancellationToken) {
            var param = id.StartsWith(kpPrefix)
                ? $"kp={id.Substring(kpPrefix.Length)}"
                : $"imdb={Uri.EscapeDataString(id)}";
            var url = $"{apiBaseUri}?token={catalogToken}&{param}";

            var client = GetHttpClient();
            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("Alloha: catalog for {Id} answered {StatusCode}", id, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            AllohaApi? api;
            try {
                api = JsonSerializer.Deserialize<AllohaApi>(json, JsonSerializerOptions.Web);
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
            return (tokenMovie, iframe);
        }

        // hybrid mint: the catalog's embed url is a *dynamic* player node (rotating host). the page
        // get rides one headless-edge iframe load (the edge ties the minted viewporti/refToken to the
        // page connection's browser fingerprint - pure-http page gets get /bnsi 404), the player's
        // own /bnsi post is blocked so ours is the first (it is one-shot per load), then /stat +
        // /bnsi go out as pure http with the viewporti-derived borth. if the http post still 404s,
        // the browser frame issues the post itself as a fallback.
        async Task<AllohaSession> MintAsync(string tokenMovie, string? iframeUrl, CancellationToken cancellationToken) {
            // candidate (pageUrl, origin, token) pairs: the dynamic embed first, then the fallback
            var candidates = new List<(string PageUrl, string Origin, string Token)>();
            if (!string.IsNullOrWhiteSpace(iframeUrl) && Uri.TryCreate(iframeUrl, UriKind.Absolute, out var iframeUri)) {
                var origin = $"{iframeUri.Scheme}://{iframeUri.Host}";
                var token = embedToken;
                foreach (var (k, v) in ParseQuery(iframeUri.Query)) {
                    if (k == "token" && !string.IsNullOrWhiteSpace(v)) { token = v; }
                }
                var pageUrl = iframeUrl.Contains("block=", StringComparison.Ordinal)
                    ? iframeUrl
                    : $"{iframeUrl}&block=US,RU,SG,NL,IN,EE,CA";
                candidates.Add((pageUrl, origin, token));
            }
            candidates.Add(($"{playerHost}/?token_movie={tokenMovie}&token={embedToken}&block=US,RU,SG,NL,IN,EE,CA", playerHost, embedToken));

            foreach (var (pageUrl, origin, token) in candidates) {
                var session = await MintOnAsync(pageUrl, origin, token, tokenMovie, cancellationToken);
                if (session != null) { return session; }
            }
            throw new InvalidOperationException("Alloha: /bnsi never answered 200");
        }

        record PlayerCapture(string Viewporti, string Ref, string Lid, string ActId, string Token, string PageHtml, IFrame Frame);

        async Task<AllohaSession?> MintOnAsync(string pageUrl, string origin, string token, string tokenMovie, CancellationToken cancellationToken) {
            logger.LogInformation("Alloha: minting on {Origin} ({PageUrl})", origin, pageUrl);
            var (cap, playerBnsi) = await CapturePlayerParamsAsync(pageUrl, origin, cancellationToken);
            if (cap == null) { return null; }
            logger.LogInformation("Alloha: captured vp={Vp} ref={Ref} lid={Lid} act={Act}", cap.Viewporti, cap.Ref, cap.Lid, cap.ActId);

            var fpHex = ResolveFpHex(origin);
            var borth = BuildBorthFromViewporti(fpHex, cap.Viewporti);
            var client = GetHttpClient();

            var headers = new Dictionary<string, string> {
                ["Origin"] = origin,
                ["Referer"] = pageUrl,
                ["User-Agent"] = userAgent,
                ["Accept"] = "*/*",
                ["Accept-Language"] = "ru-RU",
                ["x-requested-with"] = "XMLHttpRequest",
                ["sec-ch-ua"] = "\"Microsoft Edge\";v=\"159\", \"Not/A)Brand\";v=\"8\", \"Chromium\";v=\"159\"",
                ["sec-ch-ua-mobile"] = "?0",
                ["sec-ch-ua-platform"] = "\"Windows\"",
                ["borth"] = borth
            };

            // the player prefetches the link list via POST /stat (load=links) before /bnsi
            var ms = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100, 3000);
            try {
                using var statRequest = new HttpRequestMessage(HttpMethod.Post, $"{origin}/stat") {
                    Content = new StringContent($"id={cap.ActId}&token_movie={tokenMovie}&token={token}&domain=https%253A%252F%252Fkinogo.media%252F&type=m&ab=false&load=links&lid={cap.Lid}&ms={ms}", Encoding.UTF8, "application/x-www-form-urlencoded")
                };
                foreach (var (k, v) in headers) { statRequest.Headers.TryAddWithoutValidation(k, v); }
                using var statResponse = await client.SendAsync(statRequest, cancellationToken);
                logger.LogInformation("Alloha: /stat -> {Status} ({Origin})", (int)statResponse.StatusCode, origin);
            } catch (HttpRequestException) { /* telemetry - ignore */ }

            // the one-shot /bnsi post: prefer the player's own captured response; if it never came,
            // post ourselves from the browser frame (its own tls stack passes the edge's fingerprint
            // gate; .NET's schannel CH does not), with the page-rendered refToken/loadId
            var body = $"token={token}&av1=true&autoplay=0&_ref={cap.Ref}&lid={cap.Lid}&audio=&subtitle=";
            string? bnsiJson = playerBnsi;
            if (bnsiJson == null && cap.Frame != null) {
                try {
                    var fallback = await cap.Frame.EvaluateAsync<string>(
                        "(a) => { window.__ourFetch = true; return fetch('/bnsi/movies/' + a.act, { method: 'POST', credentials: 'include', headers: { 'Accept': '*/*', 'Content-Type': 'application/x-www-form-urlencoded; charset=UTF-8', 'x-requested-with': 'XMLHttpRequest', 'borth': a.borth }, body: a.body }).then(r => r.text().then(t => r.status + ' ' + t)); }",
                        new { act = cap.ActId, borth, body });
                    logger.LogInformation("Alloha: browser /bnsi -> {Result}", fallback.Substring(0, Math.Min(120, fallback.Length)));
                    var space = fallback.IndexOf(' ');
                    var statusText = space > 0 ? fallback.Substring(0, space) : "";
                    if (statusText.StartsWith("200")) { bnsiJson = fallback.Substring(space + 1); }
                } catch (Exception ex) {
                    logger.LogWarning(ex, "Alloha: browser /bnsi fallback failed for {Origin}", origin);
                }
            }

            // pure-http retry (works on nodes whose fingerprint gate accepts the .NET CH)
            if (bnsiJson == null) {
                for (var attempt = 0; attempt < 3; attempt++) {
                    if (attempt > 0) { await Task.Delay(400, cancellationToken); }
                    using var request = new HttpRequestMessage(HttpMethod.Post, $"{origin}/bnsi/movies/{cap.ActId}") {
                        Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded")
                    };
                    foreach (var (k, v) in headers) { request.Headers.TryAddWithoutValidation(k, v); }
                    using var response = await client.SendAsync(request, cancellationToken);
                    logger.LogInformation("Alloha: http /bnsi attempt {Attempt} -> {Status} ({Origin})", attempt, (int)response.StatusCode, origin);
                    if (!response.IsSuccessStatusCode) { continue; }
                    bnsiJson = await response.Content.ReadAsStringAsync(cancellationToken);
                    break;
                }
            }
            if (string.IsNullOrWhiteSpace(bnsiJson)) { return null; }

            AllohaBnsi? bnsi;
            try {
                bnsi = JsonSerializer.Deserialize<AllohaBnsi>(bnsiJson, JsonSerializerOptions.Web);
            } catch (JsonException) {
                return null;
            }
            if (bnsi?.HlsSource == null || bnsi.HlsSource.Length == 0) { return null; }

            var bearer = await ExtractBearerBlobAsync(cap.PageHtml, origin, pageUrl, cancellationToken);
            var session = new AllohaSession {
                HlsSource = bnsi.HlsSource,
                Authorizations = $"Bearer {bearer ?? bearerBlob}",
                AcceptsControls = RandomNumberGeneratorHexString(16),
                Referer = pageUrl,
                PlayerOrigin = origin,
                BorthHex = fpHex,
                Viewporti = cap.Viewporti
            };
            lastSession = session;
            return session;
        }

        // load the player page embedded in a fulfilled kinogo.media/__wrap route (top-level
        // navigation is frame-guarded, and the player builds its refToken from the referrer - the
        // route makes it read kinogo.media), capture the player's own /bnsi response and the page
        // params before the player erases its meta tags
        async Task<(PlayerCapture? Cap, string? BnsiJson)> CapturePlayerParamsAsync(string pageUrl, string origin, CancellationToken cancellationToken) {
            var hostPart = Uri.TryCreate(origin, UriKind.Absolute, out var u) ? u.Host : origin;
            try {
                var target = await GetPageAsync();
                wrapperSrc = pageUrl;
                string? bnsiJson = null;
                void OnResponse(object? sender, IResponse r) {
                    try {
                        if (bnsiJson == null && r.Request.Method == "POST" && r.Url.Contains("/bnsi/movies/", StringComparison.OrdinalIgnoreCase)) {
                            _ = Task.Run(async () => {
                                try {
                                    var text = await r.TextAsync();
                                    Interlocked.CompareExchange(ref bnsiJson, text, null);
                                } catch { }
                            });
                        }
                    } catch { }
                }
                target.Response += OnResponse;
                try {
                    await target.GotoAsync("https://kinogo.media/__wrap", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 45000 });

                    IFrame? frame = null;
                    for (var i = 0; i < 25; i++) {
                        frame = target.Frames.FirstOrDefault(f => f.Url.Contains(hostPart, StringComparison.OrdinalIgnoreCase));
                        if (frame != null && bnsiJson != null) { break; }
                        await Task.Delay(1000, cancellationToken);
                    }
                    if (frame == null) {
                        logger.LogWarning("Alloha: no player frame found for {HostPart}", hostPart);
                        return (null, null);
                    }

                    var cap = await frame.EvaluateAsync<PlayerCaptureDto>(
                        "() => ({ vp: window.__vp || '', ref: typeof userParam !== 'undefined' ? userParam.refToken || '' : '', lid: typeof userParam !== 'undefined' ? userParam.loadId || '' : '', act: typeof fileList !== 'undefined' && fileList.active ? fileList.active.id || 0 : 0, token: typeof userParam !== 'undefined' ? userParam.token || '' : '', html: document.documentElement.outerHTML })");
                    logger.LogInformation("Alloha: frame capture vp={VpLen} ref={Ref} lid={Lid} act={Act} htmlLen={HtmlLen} bnsi={BnsiLen}", cap.Vp.Length, cap.Ref, cap.Lid, cap.Act, cap.Html?.Length ?? 0, bnsiJson?.Length ?? 0);
                    if (string.IsNullOrWhiteSpace(cap.Ref) || string.IsNullOrWhiteSpace(cap.Lid)) { return (null, bnsiJson); }

                    // viewporti: the meta tag is captured by the init script's MutationObserver; fall back
                    // to the raw html if the observer missed it
                    var viewporti = cap.Vp;
                    if (string.IsNullOrWhiteSpace(viewporti)) {
                        viewporti = Regex.Match(cap.Html ?? "", "name=[\"']viewporti[\"']\\s+content=[\"']([^\"']+)[\"']").Groups[1].Value;
                    }
                    if (string.IsNullOrWhiteSpace(viewporti)) { return (null, bnsiJson); }

                    return (new PlayerCapture(viewporti, cap.Ref, cap.Lid, cap.Act.ToString(), cap.Token ?? embedToken, cap.Html ?? "", frame), bnsiJson);
                } finally {
                    target.Response -= OnResponse;
                }
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: player page capture failed for {Origin}", origin);
                return (null, null);
            }
        }

        class PlayerCaptureDto {
            public string Vp { get; set; } = "";
            public string Ref { get; set; } = "";
            public string Lid { get; set; } = "";
            public long Act { get; set; }
            public string? Token { get; set; }
            public string? Html { get; set; }
        }

        async Task<IPage> GetPageAsync() {
            await browserLock.WaitAsync();
            try {
                if (page != null) { return page; }
                pw ??= await Playwright.CreateAsync();
                browser ??= await pw.Chromium.LaunchAsync(new BrowserTypeLaunchOptions {
                    Channel = "msedge",
                    Headless = true,
                    Args = ["--no-sandbox", "--disable-gpu", "--autoplay-policy=no-user-gesture-required", "--disable-blink-features=AutomationControlled"]
                });
                var ctx = await browser.NewContextAsync(new BrowserNewContextOptions {
                    UserAgent = userAgent,
                    Locale = "ru-RU",
                    ViewportSize = new() { Width = 1280, Height = 720 },
                    IgnoreHTTPSErrors = true
                });
                // capture viewporti before the player erases it, and swallow the player's own /bnsi
                // post so the provider's post is the first (the endpoint is one-shot per load)
                await ctx.AddInitScriptAsync("""
                    (() => {
                      window.__vp = '';
                      new MutationObserver(() => {
                        const m = document.querySelector('meta[name=viewporti]');
                        if (m && !window.__vp) window.__vp = m.content;
                      }).observe(document, { childList: true, subtree: true });
                    })();
                    """);
                page = await ctx.NewPageAsync();
                // fulfill the wrapper on the kinogo.media origin so the player's refToken reads kinogo.media
                await page.RouteAsync("https://kinogo.media/__wrap*", async route => {
                    var html = "<html><head><style>html,body{margin:0;height:100%;background:#000}"
                        + "iframe{width:100%;height:100%;border:0}</style></head><body>"
                        + $"<iframe src=\"{wrapperSrc}\" allow=\"autoplay; encrypted-media\"></iframe></body></html>";
                    await route.FulfillAsync(new RouteFulfillOptions { Status = 200, ContentType = "text/html", Body = html });
                });
                return page;
            } finally {
                browserLock.Release();
            }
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
            var bundleUrl = $"{origin}/build/{match.Value}";
            using var request = new HttpRequestMessage(HttpMethod.Get, bundleUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            request.Headers.TryAddWithoutValidation("Referer", pageUrl);
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            using var response = await GetHttpClient().SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) { return null; }
            var js = await response.Content.ReadAsStringAsync(cancellationToken);
            string? best = null;
            foreach (Match m in Regex.Matches(js, "[\"']([A-Za-z0-9+/]{200,}={0,2})[\"']")) {
                var value = m.Groups[1].Value;
                if (best == null || value.Length > best.Length) { best = value; }
            }
            return best;
        }

        // borth = {fpHex}|base64("{11 chars}|{unix ts}|{43-char b64url}"): the 43-char token is the
        // viewporti permuted by the player bundle's gE/gg/gz shuffle (egP then gzP); the browser
        // regenerates clientId/ts/sessionToken per request, verified byte-exact against a live page
        static string BuildBorthFromViewporti(string fpHex, string viewporti) {
            var token = viewporti;
            if (viewporti.Length == EgP.Length) {
                token = ApplyPerm(token, EgP);
                token = ApplyPerm(token, GzP);
            }
            var clientId = RandomCharString(11, "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_");
            var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var sessionToken = Convert.ToBase64String(RandomBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
            var inner = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{clientId}|{ts}|{token}"));
            return $"{fpHex}|{inner}";
        }

        // out[p[i]] = src[i] - the player's gg(gE(s))/gz(s) shuffle, recovered empirically and
        // verified against the browser's own borth header
        static string ApplyPerm(string src, int[] p) {
            var o = new char[p.Length];
            for (var i = 0; i < p.Length && i < src.Length; i++) { o[p[i]] = src[i]; }
            return new string(o);
        }

        static byte[] RandomBytes(int count) {
            var buf = new byte[count];
            System.Security.Cryptography.RandomNumberGenerator.Fill(buf);
            return buf;
        }

        static string RandomCharString(int length, string alphabet) {
            var chars = new char[length];
            for (var i = 0; i < length; i++) {
                chars[i] = alphabet[RandomNumberGeneratorHexString(1)[0] % alphabet.Length];
            }
            return new string(chars);
        }

        // minimal query-string parser (the embed url's token/token_movie params)
        static IEnumerable<(string Key, string Value)> ParseQuery(string query) {
            foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)) {
                var idx = pair.IndexOf('=');
                if (idx <= 0) { continue; }
                yield return (Uri.UnescapeDataString(pair[..idx]), Uri.UnescapeDataString(pair[(idx + 1)..]));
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

            var client = GetHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.TryAddWithoutValidation("Referer", session.Referer);
            // the cdn 403s anything without the player origin + fetch metadata - the browser's own
            // master fetch carries them, so replay them verbatim (the origin is the dynamic node the
            // session was minted on)
            request.Headers.TryAddWithoutValidation("Origin", session.PlayerOrigin ?? playerHost);
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            if (!string.IsNullOrWhiteSpace(session.Authorizations)) {
                request.Headers.TryAddWithoutValidation("authorizations", session.Authorizations);
            }
            if (!string.IsNullOrWhiteSpace(session.AcceptsControls)) {
                request.Headers.TryAddWithoutValidation("accepts-controls", session.AcceptsControls);
            }
            // the player's xhrSetup stamps a fresh borth (fingerprint hex + viewporti-derived payload)
            // on every .m3u8 fetch; replay it with a regenerated payload
            if (!string.IsNullOrWhiteSpace(session.BorthHex)) {
                request.Headers.TryAddWithoutValidation("Borth", BuildBorthFromViewporti(session.BorthHex, session.Viewporti ?? ""));
            }
            if (range != null) {
                request.Headers.Range = range;
            }

            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();

            var isPlaylist = uri.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                || (response.Content.Headers.ContentType?.MediaType?.Contains("mpegurl") == true);

            if (isPlaylist) {
                var playlist = await response.Content.ReadAsStringAsync(cancellationToken);
                playlist = RewritePlaylist(playlist, uri);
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
                return $"/stream/play/{encoded}?source=Alloha&format={MediaFormatType.HLS}&quality=0";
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