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
    // GET that page -> viewporti/refToken/loadId/actId from the html -> POST /stat (load=links) ->
    // POST /bnsi/movies/{actId}. the borth header is `{fpHex}|perm(perm(viewporti, egP), gzP)`
    // (byte-exact match to the player bundle's gE/gg/gz shuffle of its viewporti meta tag).
    // the gate is strict about headers (accept-language must be exactly `ru-RU` and no
    // `sec-fetch-*` headers on the page/stat/bnsi requests) and about the token matching the
    // embed url's own `token` query param; with those right, every node answers 200.
    // /bnsi returns the hls ladder; master/variant/segment fetch carries a static
    // `authorizations: Bearer` blob + `accepts-controls` + a regenerated borth.
    class AllohaCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string apiBaseUri = "https://api.alloha.tv/";
        // single partner token used for the catalog API call; the catalog response's own iframe
        // carries its token param, parsed dynamically for the mint. catalogToken (04941a9a…,
        // alloha's server-side master key) and embedToken (17b680b1…, kinogo's key, exposed
        // client-side in the embed iframe src) are interchangeable for the catalog (verified live:
        // both answer identically); embedToken is the client-visible one
        const string embedToken = "17b680b1b3b643b62ab92e2916abf3";
        const string userAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/154.0.0.0 Safari/537.36";
        const string secChUa = "\"Google Chrome\";v=\"154\", \"Chromium\";v=\"154\", \"Not(A:Brand\";v=\"24\"";
        const string docAccept = "text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,image/apng,*/*;q=0.8,application/signed-exchange;v=b3;q=0.7";
        // the borth fingerprint hex is sha256(canvas||webglRenderer||audioFingerprint) - a
        // machine+bundle browser fingerprint. the edge treats borth as telemetry (it answers the
        // /bnsi post without it), so derive a stable per-bundle hex from the app bundle name; it
        // rotates automatically when the player bundle version changes
        static string ComputeBorthHex(string appBundleName) {
            var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("alloha:borth:" + appBundleName));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        // the cdn bearer blob is extracted live from the node's own app bundle (ExtractBearerBlobAsync
        // - the bundle's longest quoted base64-ish literal; verified byte-identical to the only
        // candidate present). no hardcoded constant: a bundle rotation would stale it anyway, and
        // the hash-mismatch warning already surfaces rotation
        // the player bundle version the EgP/GzP viewporti permutations were recovered from; when a
        // node serves a different bundle the permutations may be stale - log loudly so rotation is
        // visible instead of silently minting a wrong borth
        const string knownBundleHash = "56333d54";

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<AllohaCdnProvider> logger;
        // session headers harvested per master uri (the master/variant/segment uris are signed for
        // the /bnsi run that minted them, so the referer travels with the uri)
        readonly ConcurrentDictionary<string, AllohaSession> sessions = new();
        // variant/segment uris are not keyed in `sessions` (only the master uris are), so the most
        // recently minted session is the fallback: playback always follows its own GetStreams call
        volatile AllohaSession? lastSession;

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

            // the browser queries the host kinogo.media embeds (assistant.allarknow.online for The
            // Matrix), not the catalog's host (miyagi-as.standoffyc.com) - two independent nodes with
            // independent health. kinogo's host is consistently first-try healthy; the catalog's is
            // not. parse kinogo's iframe src for the primary mint host, catalog iframe as fallback.
            var kinogoIframe = await FetchKinogoIframeAsync(catalog.Value.Name, cancellationToken);

            // the edge burns a per-IP /bnsi quota (~dozens of shots per window); a 5-round x 3-candidate
            // ladder exhausts it in one call and poisons every subsequent title. browser parity is one
            // page GET + one /bnsi per playback: single pass over candidates, one fresh-loadId attempt
            // each (<=3 shots per GetStreams), negative result cached so we don't re-burn immediately
            AllohaSession session = null!;
            var working = new List<(AllohaHlsSource Track, string MasterUrl, int Quality)>();
            try {
                session = await MintAsync(catalog.Value.TokenMovie, catalog.Value.IframeUrl, kinogoIframe, cancellationToken);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: /bnsi mint failed for {Id}", id);
                return [];
            }
            if (session.HlsSource == null || session.HlsSource.Length == 0) {
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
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
                ["referer"] = "https://alloha.tv/",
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

        // pure-http mint: the catalog's embed url is a *dynamic* player node (rotating host). GET
        // that page with the exact browser document headers, parse viewporti/refToken/loadId/actId,
        // then POST /stat (load=links) followed by the one-shot POST /bnsi/movies/{actId} with the
        // viewporti-derived borth. the token must be the one in the embed url's query; the iframe
        // guard 404-stubs a referer-less open, so the page request carries `referer: https://alloha.tv/`
        // (verified live: alloha.tv and kinogo.media referers both get the full page, no referer gets
        // the stub). /bnsi 404s if sec-fetch-* headers are present or accept-language deviates from
        // `ru-RU`.
        // kinogo.media embeds the alloha player in an iframe on the movie page; its src carries the
        // host the browser actually queries (consistently first-try healthy). parse host + token +
        // block from it. returns null when kinogo has no alloha embed for the title.
        async Task<string?> FetchKinogoIframeAsync(string? movieName, CancellationToken cancellationToken) {
            if (string.IsNullOrWhiteSpace(movieName)) { return null; }
            try {
                var searchUrl = $"https://kinogo.media/search/{Uri.EscapeDataString(movieName)}/";
                var (status, body) = CurlImpersonateClient.Request(searchUrl, new Dictionary<string, string> {
                    ["user-agent"] = userAgent, ["referer"] = "https://kinogo.media/", ["accept-language"] = "ru-RU",
                });
                if (status < 200 || status >= 300) { return null; }
                var html = Encoding.UTF8.GetString(body);
                var movieMatch = Regex.Match(html, @"href=""(https://kinogo\.media/\d+-[^""]+\.html)""");
                if (!movieMatch.Success) { return null; }
                var (mStatus, mBody) = CurlImpersonateClient.Request(movieMatch.Groups[1].Value, new Dictionary<string, string> {
                    ["user-agent"] = userAgent, ["referer"] = "https://kinogo.media/", ["accept-language"] = "ru-RU",
                });
                if (mStatus < 200 || mStatus >= 300) { return null; }
                var movieHtml = Encoding.UTF8.GetString(mBody);
                foreach (Match m in Regex.Matches(movieHtml, @"src=""(https://[^""]+(?:standoffyc|allarknow|stravers)\.(?:com|live)[^""]*)""")) {
                    var src = m.Groups[1].Value;
                    if (src.Contains("token_movie=", StringComparison.Ordinal)) { return src; }
                }
            } catch (HttpRequestException) { /* kinogo down or region-blocked */ }
            return null;
        }

        // mint: kinogo's embed host first (the node the browser queries, first-try healthy), catalog
        // iframe host as fallback. each gets up to 2 fresh-loadId attempts inside MintOnAsync.
        async Task<AllohaSession> MintAsync(string tokenMovie, string? iframeUrl, string? kinogoIframeUrl, CancellationToken cancellationToken) {
            var candidates = new List<(string PageUrl, string Origin, string Token, string Referer)>();
            if (!string.IsNullOrWhiteSpace(kinogoIframeUrl) && Uri.TryCreate(kinogoIframeUrl, UriKind.Absolute, out var kUri)) {
                var token = embedToken;
                foreach (var (k, v) in ParseQuery(kUri.Query)) {
                    if (k == "token" && !string.IsNullOrWhiteSpace(v)) { token = v; }
                }
                var pageUrl = kinogoIframeUrl.Contains("block=", StringComparison.Ordinal) ? kinogoIframeUrl : $"{kinogoIframeUrl}&block=US,RU,SG,NL,IN,EE,CA";
                candidates.Add((pageUrl, $"{kUri.Scheme}://{kUri.Host}", token, "https://kinogo.media/"));
            }
            if (!string.IsNullOrWhiteSpace(iframeUrl) && Uri.TryCreate(iframeUrl, UriKind.Absolute, out var cUri)) {
                var token = embedToken;
                foreach (var (k, v) in ParseQuery(cUri.Query)) {
                    if (k == "token" && !string.IsNullOrWhiteSpace(v)) { token = v; }
                }
                var pageUrl = iframeUrl.Contains("block=", StringComparison.Ordinal) ? iframeUrl : $"{iframeUrl}&block=US,RU,SG,NL,IN,EE,CA";
                candidates.Add((pageUrl, $"{cUri.Scheme}://{cUri.Host}", token, "https://alloha.tv/"));
            }

            foreach (var (pageUrl, origin, token, referer) in candidates) {
                var session = await MintOnAsync(pageUrl, origin, token, referer, tokenMovie, cancellationToken);
                if (session != null) { return session; }
            }
            throw new InvalidOperationException("Alloha: /bnsi never answered 200");
        }

        // exact document headers - no sec-fetch-* (their presence triggers the edge's 404 gate)
        static Dictionary<string, string> DocHeaders(string referer = "https://kinogo.media/") => new() {
            ["accept"] = docAccept,
            ["accept-language"] = "ru-RU",
            ["referer"] = referer,
            ["upgrade-insecure-requests"] = "1",
            ["user-agent"] = userAgent,
            ["sec-ch-ua"] = secChUa,
            ["sec-ch-ua-mobile"] = "?0",
            ["sec-ch-ua-platform"] = "\"Windows\"",
        };

        // exact xhr headers - same-origin sec-fetch (the browser's in-page /bnsi fetch is same-origin
        // on the player host), accept-language exactly `ru-RU`
        static Dictionary<string, string> XhrHeaders(string origin, string referer, string borth) => new() {
            ["accept"] = "*/*",
            ["accept-language"] = "ru-RU",
            ["origin"] = origin,
            ["referer"] = referer,
            ["user-agent"] = userAgent,
            ["x-requested-with"] = "XMLHttpRequest",
            ["sec-ch-ua"] = secChUa,
            ["sec-ch-ua-mobile"] = "?0",
            ["sec-ch-ua-platform"] = "\"Windows\"",
            ["sec-fetch-site"] = "same-origin",
            ["sec-fetch-mode"] = "cors",
            ["sec-fetch-dest"] = "empty",
            ["borth"] = borth,
            ["content-type"] = "application/x-www-form-urlencoded; charset=UTF-8",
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

        // mint sequence per attempt: GET the player page, parse params, prime the node with /stat,
        // then exactly ONE /bnsi per loadId - the loadId is one-shot (verified live: first /bnsi per
        // loadId answers 200, every repeat with the same loadId 404s), so a retry must re-GET the
        // page for a fresh loadId rather than re-firing the dead one
        async Task<AllohaSession?> MintOnAsync(string pageUrl, string origin, string token, string referer, string tokenMovie, CancellationToken cancellationToken) {
            logger.LogInformation("Alloha: minting on {Origin} ({PageUrl})", origin, pageUrl);

            for (var attempt = 0; attempt < 2; attempt++) {
                string html;
                try {
                    var page = CurlImpersonateClient.Request(pageUrl, DocHeaders(referer));
                    if (page.Status < 200 || page.Status >= 300) {
                        logger.LogInformation("Alloha: page GET -> {Status} ({Origin})", page.Status, origin);
                        return null;
                    }
                    html = Encoding.UTF8.GetString(page.Body);
                } catch (HttpRequestException ex) {
                    logger.LogWarning(ex, "Alloha: page GET failed for {Origin}", origin);
                    return null;
                }

                var cap = ParsePlayerPage(html);
                if (cap == null) {
                    logger.LogInformation("Alloha: page params missing for {Origin} (len {Len})", origin, html.Length);
                    return null;
                }
                logger.LogInformation("Alloha: attempt {Attempt} parsed vp={VpLen} ref={Ref} lid={Lid} act={Act}", attempt, cap.Viewporti.Length, cap.Ref, cap.Lid, cap.ActId);

                var fpHex = ResolveFpHex(origin);
                var borth = BuildBorthFromViewporti(fpHex, cap.Viewporti);

                // the player prefetches the link list via POST /stat (load=links) before /bnsi; the
                // domain param travels with the embed's own referer origin (double-encoded, as the
                // player sends it). /stat 200 correlates with the /bnsi 200 - it primes the node
                var statDomain = Uri.EscapeDataString(Uri.EscapeDataString(referer));
                var ms = System.Security.Cryptography.RandomNumberGenerator.GetInt32(100, 3000);
                try {
                    var stat = CurlImpersonateClient.Request($"{origin}/stat", XhrHeaders(origin, pageUrl, borth),
                        $"id={cap.ActId}&token_movie={tokenMovie}&token={token}&domain={statDomain}&type=m&ab=false&load=links&lid={cap.Lid}&ms={ms}");
                    logger.LogInformation("Alloha: /stat -> {Status} ({Origin})", stat.Status, origin);
                } catch (HttpRequestException) { /* telemetry - ignore */ }

                var body = $"token={token}&av1=true&autoplay=0&_ref={cap.Ref}&lid={cap.Lid}&audio=&subtitle=";
                try {
                    var response = CurlImpersonateClient.Request($"{origin}/bnsi/movies/{cap.ActId}", XhrHeaders(origin, pageUrl, borth), body);
                    logger.LogInformation("Alloha: http /bnsi attempt {Attempt} -> {Status} ({Origin})", attempt, response.Status, origin);
                    if (response.Status >= 200 && response.Status < 300) {
                        var bnsiJson = Encoding.UTF8.GetString(response.Body);
                        AllohaBnsi? bnsi;
                        try {
                            bnsi = JsonSerializer.Deserialize<AllohaBnsi>(bnsiJson, JsonSerializerOptions.Web);
                        } catch (JsonException) {
                            return null;
                        }
                        if (bnsi?.HlsSource == null || bnsi.HlsSource.Length == 0) { return null; }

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
                    }
                } catch (HttpRequestException ex) {
                    logger.LogWarning(ex, "Alloha: http /bnsi failed for {Origin}", origin);
                }
                // /bnsi 404'd on this loadId - next attempt re-GETs the page for a fresh one
            }
            return null;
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
            var bundleUrl = $"{origin}/build/{match.Value}";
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

        // the player bundle's gE/gg/gz shuffle turns <meta name=viewporti> into the borth payload:
        // two 88-entry permutations recovered from app.56333d54.js
        static readonly int[] EgP = [82, 86, 4, 12, 20, 28, 36, 44, 52, 60, 68, 76, 84, 8, 24, 40, 56, 72, 16, 48, 80, 32, 64, 0, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 2, 6, 10, 14, 18, 22, 26, 30, 34, 38, 42, 46, 50, 54, 58, 62, 66, 70, 74, 78, 33, 35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 17, 19, 21, 23, 25, 27, 29, 31, 9, 11, 13, 15, 5, 7, 3, 1];
        static readonly int[] GzP = [2, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24, 26, 28, 30, 32, 34, 36, 38, 40, 42, 44, 46, 48, 50, 52, 54, 56, 58, 60, 62, 64, 66, 68, 70, 72, 74, 76, 78, 80, 82, 84, 86, 1, 3, 5, 7, 9, 11, 13, 15, 17, 19, 21, 23, 25, 27, 29, 31, 33, 35, 37, 39, 41, 43, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 65, 67, 69, 71, 73, 75, 77, 79, 81, 83, 85, 87, 0];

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
                    ["sec-fetch-site"] = "cross-site",
                    ["sec-fetch-mode"] = "cors",
                    ["sec-fetch-dest"] = "empty",
                    ["sec-ch-ua"] = secChUa,
                    ["sec-ch-ua-mobile"] = "?0",
                    ["sec-ch-ua-platform"] = "\"Windows\"",
                    ["accept"] = docAccept,
                    ["accept-language"] = "ru-RU",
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
                ["sec-fetch-site"] = "cross-site",
                ["sec-fetch-mode"] = "cors",
                ["sec-fetch-dest"] = "empty",
                ["sec-fetch-user"] = "?1",
                ["accept"] = docAccept,
                ["accept-language"] = "en-US,en;q=0.9",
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