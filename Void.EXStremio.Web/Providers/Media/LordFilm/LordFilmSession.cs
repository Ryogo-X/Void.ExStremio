using System.Text;

namespace Void.EXStremio.Web.Providers.Media.LordFilm {
    // HTTP session for the lordfilm DLE site: solves the get_jhash js challenge, keeps a
    // cookie jar per origin and follows the mirror redirects (gw -> rg/we/...). The named
    // http client runs with AllowAutoRedirect=false so every hop (and its Set-Cookie) is
    // captured manually - the challenge needs the __js_p_/__hash_ cookies kept per hop.
    class LordFilmSession {
        readonly string entryHost;
        readonly HttpClient client;
        readonly SemaphoreSlim refreshLock = new(1, 1);

        readonly Dictionary<string, Dictionary<string, string>> cookieJars = new(StringComparer.OrdinalIgnoreCase);
        readonly object cookiesLock = new();

        volatile string activeHost;

        public LordFilmSession(string entryHost, IHttpClientFactory httpClientFactory) {
            this.entryHost = NormalizeHost(entryHost);
            activeHost = this.entryHost;

            client = httpClientFactory.CreateClient(nameof(LordFilmCdnProvider));
        }

        // the host currently serving pages - may differ from the entry after a mirror redirect
        public string ActiveHost => activeHost;

        #region Public
        public async Task<string?> Search(string title, CancellationToken cancellationToken = default) {
            if (string.IsNullOrWhiteSpace(title)) { return null; }

            var html = await Request("POST", $"{activeHost}/search-result/", $"do=search&subaction=search&story={Uri.EscapeDataString(title)}", cancellationToken);

            if (string.IsNullOrEmpty(html) && !SameOrigin(activeHost, entryHost)) {
                // the mirror may have died without a redirect - fall back to the entry host
                activeHost = entryHost;
                html = await Request("POST", $"{entryHost}/search-result/", $"do=search&subaction=search&story={Uri.EscapeDataString(title)}", cancellationToken);
            }

            return html;
        }

        public async Task<string?> FetchPage(string pageUri, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(pageUri)) { return null; }

            return await Request("GET", Absolutize(pageUri, activeHost), null, cancellationToken);
        }

        // raw fetch without the session cookies - the embed api and the cdn do not need them
        public async Task<string?> Fetch(string url, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(url)) { return null; }

            var resp = await Send("GET", url, null, attachCookies: false, cancellationToken);
            return resp != null && resp.Status == 200 ? resp.Content : null;
        }
        #endregion

        #region Request
        async Task<string?> Request(string method, string url, string? data, CancellationToken cancellationToken, bool attachCookies = true) {
            var currentUrl = url;
            var currentMethod = method;
            var currentData = data;
            var currentOrigin = OriginOf(currentUrl);

            var redirects = 0;
            var challenges = 0;

            while (redirects < 8 && challenges < 4) {
                var resp = await Send(currentMethod, currentUrl, currentData, attachCookies, cancellationToken);
                if (resp == null) { return null; }

                if (resp.Status is >= 300 and < 400 && !string.IsNullOrEmpty(resp.Location)) {
                    var nextUrl = Absolutize(resp.Location, currentUrl);
                    var nextOrigin = OriginOf(nextUrl);
                    var crossOrigin = nextOrigin != null && !SameOrigin(nextOrigin, currentOrigin);
                    var siteOrigin = nextOrigin != null && IsSiteOrigin(nextOrigin);

                    if (attachCookies && crossOrigin && siteOrigin) {
                        activeHost = nextOrigin!;
                    }

                    var preserveMethod = resp.Status is 307 or 308;

                    // 302/303 to another mirror: restart the original POST on the new origin,
                    // otherwise the site gets a GET without the body and search returns empty
                    if (!preserveMethod && currentMethod != "GET" && crossOrigin && siteOrigin) {
                        currentUrl = ReplaceOrigin(currentUrl, nextOrigin!);
                        currentMethod = method;
                        currentData = data;
                        currentOrigin = nextOrigin;
                        redirects++;
                        continue;
                    }

                    currentUrl = nextUrl;
                    currentOrigin = nextOrigin ?? currentOrigin;

                    if (!preserveMethod) {
                        currentMethod = "GET";
                        currentData = null;
                    }

                    redirects++;
                    continue;
                }

                if (resp.Status == 200 && resp.Content.Contains("get_jhash", StringComparison.Ordinal)) {
                    if (!attachCookies) { return null; }

                    var solvedOrigin = await SolveChallengeAsync(currentOrigin!, cancellationToken);
                    if (solvedOrigin == null) { return null; }

                    if (!SameOrigin(solvedOrigin, currentOrigin)) {
                        currentUrl = ReplaceOrigin(currentUrl, solvedOrigin);
                        currentMethod = method;
                        currentData = data;
                    }

                    currentOrigin = solvedOrigin;
                    challenges++;
                    continue;
                }

                if (resp.Status == 200) { return resp.Content; }

                break;
            }

            return null;
        }

        // solves the get_jhash challenge on the given origin: the site sets __js_p_=code,...,
        // the client computes __jhash_ = get_jhash(code) + __jua_ = encoded ua, reloads; the
        // server answers with a 302 + __hash_ cookie, after which the real page is served
        async Task<string?> SolveChallengeAsync(string origin, CancellationToken cancellationToken) {
            if (string.IsNullOrEmpty(origin)) { return null; }

            await refreshLock.WaitAsync(cancellationToken);

            try {
                var currentOrigin = origin;

                for (var round = 0; round < 8; round++) {
                    var resp = await Send("GET", $"{currentOrigin}/", null, attachCookies: true, cancellationToken);
                    if (resp == null) { return null; }

                    var redirects = 0;
                    while (resp.Status is >= 300 and < 400 && !string.IsNullOrEmpty(resp.Location) && redirects++ < 5) {
                        var nextUrl = Absolutize(resp.Location, $"{currentOrigin}/");
                        var nextOrigin = OriginOf(nextUrl);

                        if (nextOrigin != null && IsSiteOrigin(nextOrigin)) {
                            currentOrigin = nextOrigin;
                            activeHost = nextOrigin;
                        }

                        resp = await Send("GET", nextUrl, null, attachCookies: true, cancellationToken);
                        if (resp == null) { return null; }
                    }

                    if (resp.Status == 200 && !resp.Content.Contains("get_jhash", StringComparison.Ordinal)) {
                        return currentOrigin;
                    }

                    if (!TryGetCookie(currentOrigin, "__js_p_", out var js) || string.IsNullOrEmpty(js)) { return null; }

                    var parts = js.Split(',');
                    if (parts.Length == 0 || !long.TryParse(parts[0], out var code)) { return null; }

                    SetCookie(currentOrigin, "__jhash_", GetJhash(code).ToString());
                    SetCookie(currentOrigin, "__jua_", FixedEncode(UserAgent));

                    await Task.Delay(150, cancellationToken);
                }

                return null;
            } finally {
                refreshLock.Release();
            }
        }
        #endregion

        #region Send
        async Task<Resp?> Send(string method, string url, string? data, bool attachCookies, CancellationToken cancellationToken) {
            try {
                var origin = OriginOf(url);

                using var req = new HttpRequestMessage(new HttpMethod(method), url);
                req.Headers.Accept.ParseAdd("text/html,application/xhtml+xml,application/xml;q=0.9,image/avif,image/webp,*/*;q=0.8");
                req.Headers.TryAddWithoutValidation("Upgrade-Insecure-Requests", "1");

                if (attachCookies && origin != null) {
                    var cookie = CookieHeader(origin);
                    if (!string.IsNullOrEmpty(cookie)) {
                        req.Headers.TryAddWithoutValidation("Cookie", cookie);
                    }
                }

                if (!string.IsNullOrEmpty(data)) {
                    req.Content = new StringContent(data, Encoding.UTF8, "application/x-www-form-urlencoded");
                }

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, cancellationToken);

                ParseSetCookie(resp, origin);

                var content = string.Empty;
                if ((int)resp.StatusCode is >= 200 and < 300) {
                    content = await resp.Content.ReadAsStringAsync(cancellationToken);
                }

                return new Resp() {
                    Status = (int)resp.StatusCode,
                    Location = resp.Headers.Location?.ToString(),
                    Content = content ?? string.Empty
                };
            } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) {
                return null;
            }
        }

        string UserAgent => client.DefaultRequestHeaders.UserAgent.ToString();
        #endregion

        #region Cookies
        void SetCookie(string origin, string name, string? value) {
            if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(name)) { return; }

            lock (cookiesLock) {
                if (!cookieJars.TryGetValue(origin, out var jar)) {
                    cookieJars[origin] = jar = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                if (string.IsNullOrEmpty(value)) { jar.Remove(name); } else { jar[name] = value; }
            }
        }

        bool TryGetCookie(string origin, string name, out string? value) {
            lock (cookiesLock) {
                value = null;
                return !string.IsNullOrEmpty(origin)
                    && cookieJars.TryGetValue(origin, out var jar)
                    && jar.TryGetValue(name, out value)
                    && !string.IsNullOrEmpty(value);
            }
        }

        string? CookieHeader(string origin) {
            lock (cookiesLock) {
                if (!cookieJars.TryGetValue(origin, out var jar) || jar.Count == 0) { return null; }

                var sb = new StringBuilder();
                foreach (var c in jar) {
                    if (sb.Length > 0) { sb.Append("; "); }
                    sb.Append(c.Key).Append('=').Append(c.Value);
                }

                return sb.ToString();
            }
        }

        void ParseSetCookie(HttpResponseMessage resp, string? origin) {
            if (string.IsNullOrEmpty(origin) || !resp.Headers.TryGetValues("Set-Cookie", out var values)) { return; }

            foreach (var raw in values) {
                var parts = raw.Split(';');
                var pair = parts[0];
                var eq = pair.IndexOf('=');

                if (eq <= 0) { continue; }

                var name = pair.Substring(0, eq).Trim();
                var value = pair.Substring(eq + 1);
                var delete = string.IsNullOrEmpty(value);

                for (var i = 1; i < parts.Length && !delete; i++) {
                    var attr = parts[i].Trim();

                    if (attr.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(attr.Substring(8), out var age) && age <= 0) {
                        delete = true;
                    }
                }

                SetCookie(origin, name, delete ? null : value);
            }
        }
        #endregion

        #region Challenge
        // get_jhash(b) from the site's check script - 1.68M rounds, ~10ms
        public static int GetJhash(long b) {
            long x = 123456789, k = 0;

            for (long i = 0; i < 1677696; i++) {
                x = ((x + b) ^ (x + (x % 3) + (x % 17) + b) ^ i) % 16776960;

                if (x % 117 == 0) { k = (k + 1) % 1111; }
            }

            return (int)k;
        }

        // fixedEncodeURIComponent from the site's check script
        public static string FixedEncode(string str) {
            return Uri.EscapeDataString(str)
                .Replace("!", "%21")
                .Replace("'", "%27")
                .Replace("(", "%28")
                .Replace(")", "%29")
                .Replace("*", "%2A");
        }
        #endregion

        #region Helpers
        static string NormalizeHost(string host) => (host ?? string.Empty).Trim().TrimEnd('/');

        static string? OriginOf(string url) {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) { return null; }

            return u.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        static bool SameOrigin(string? a, string? b)
            => string.Equals((a ?? string.Empty).TrimEnd('/'), (b ?? string.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);

        bool IsSiteOrigin(string? origin) {
            return !string.IsNullOrEmpty(origin)
                && string.Equals(RootDomain(origin), RootDomain(entryHost), StringComparison.OrdinalIgnoreCase);
        }

        static string RootDomain(string value) {
            if (string.IsNullOrEmpty(value)) { return string.Empty; }

            var host = value;
            if (Uri.TryCreate(value, UriKind.Absolute, out var u)) { host = u.Host; }

            host = host.Trim().TrimEnd('.').ToLowerInvariant();

            if (System.Net.IPAddress.TryParse(host, out _)) { return host; }

            var parts = host.Split('.');
            return parts.Length >= 2 ? $"{parts[^2]}.{parts[^1]}" : host;
        }

        static string Absolutize(string url, string? baseUrl) {
            if (string.IsNullOrEmpty(url)) { return baseUrl ?? string.Empty; }

            if (url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { return url; }
            if (url.StartsWith("//", StringComparison.Ordinal)) { return "https:" + url; }

            if (!string.IsNullOrEmpty(baseUrl) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var b) && Uri.TryCreate(b, url, out var abs)) {
                return abs.AbsoluteUri;
            }

            return url;
        }

        static string ReplaceOrigin(string url, string origin) {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || string.IsNullOrEmpty(origin)) { return url; }

            return origin.TrimEnd('/') + u.PathAndQuery;
        }

        sealed class Resp {
            public int Status;
            public string? Location;
            public string Content = string.Empty;
        }
        #endregion
    }
}