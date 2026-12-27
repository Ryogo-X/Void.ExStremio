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
    // the chain is session-bound: the player page mints a ws `sid` (pure-js rsa-oaep+aes-gcm blob),
    // the ws delivers a `config_update` with the `edge_hash`, and POST /bnsi/movies/{actId} returns
    // the hls ladder whose master uris are signed for that session. the master/variant/segment fetch
    // carries an `authorizations: Bearer {static blob}` + `accepts-controls` header pair. a valid sid
    // can only be minted by the player's own js, so the provider keeps one headless-edge page that
    // navigates per title and harvests sid/edge_hash/hlsSource/headers; everything after that
    // (master -> variant -> segment) is plain http through GetMedia with the harvested headers.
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

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<AllohaCdnProvider> logger;
        // session headers harvested per master uri (the master/variant/segment uris are signed for
        // the ws session that /bnsi ran in, so the headers travel with the uri)
        readonly ConcurrentDictionary<string, AllohaSession> sessions = new();
        // variant/segment uris are not keyed in `sessions` (only the master uris are), so the most
        // recently minted session is the fallback: playback always follows its own GetStreams call
        volatile AllohaSession? lastSession;

        // one headless-edge page, reused across titles (navigated per mint)
        readonly SemaphoreSlim browserLock = new(1, 1);
        IPlaywright? pw;
        IBrowser? browser;
        IPage? page;

        // the alloha player erases its body when navigated top-level, so the mint navigates through
        // a local iframe wrapper (the shape the working browser capture used)
        readonly SemaphoreSlim wrapperLock = new(1, 1);
        HttpListener? wrapperListener;
        string wrapperSrc = "";
        string wrapperUrl = "";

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

            var tokenMovie = await FetchTokenMovieAsync(id, cancellationToken);
            if (string.IsNullOrWhiteSpace(tokenMovie)) {
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            AllohaSession session;
            try {
                session = await MintAsync(tokenMovie!, cancellationToken);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Alloha: sid mint failed for {Id}", id);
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

        async Task<string?> FetchTokenMovieAsync(string id, CancellationToken cancellationToken) {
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

            return api?.Data?.TokenMovie;
        }

        // navigate the player page in the shared headless-edge page and harvest the session: the ws
        // sid (from the ws url), the edge_hash (from the config_update frame), the hls ladder (from
        // the /bnsi response) and the master request's authorizations/accepts-controls headers
        async Task<AllohaSession> MintAsync(string tokenMovie, CancellationToken cancellationToken) {
            var target = await GetPageAsync();
            var url = $"{playerHost}/?token_movie={tokenMovie}&token={embedToken}";

            string? wsSid = null;
            string? edgeHash = null;
            string? bnsiJson = null;
            string? masterUrl = null;
            string? authorizations = null;
            string? acceptsControls = null;

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            void OnWebSocket(object? sender, IWebSocket ws) {
                try {
                    if (ws.Url.Contains("/ws/") && ws.Url.Contains("sid=")) {
                        wsSid = Regex.Match(ws.Url, "sid=([^&]+)").Groups[1].Value;
                    }
                    ws.FrameReceived += (_, f) => {
                        try {
                            if (f.Text != null && f.Text.Contains("\"config_update\"", StringComparison.Ordinal) && edgeHash == null) {
                                using var doc = JsonDocument.Parse(f.Text);
                                if (doc.RootElement.TryGetProperty("edge_hash", out var eh)) { edgeHash = eh.GetString(); }
                            }
                        } catch { }
                    };
                } catch { }
            }

            target.WebSocket += OnWebSocket;
            void Signal() {
                if (bnsiJson != null && authorizations != null) { tcs.TrySetResult(true); }
            }
            target.Response += (_, r) => {
                try {
                    if (r.Url.Contains("/bnsi/movies/") && r.Request.Method == "POST" && bnsiJson == null) {
                        _ = Task.Run(async () => {
                            try {
                                var text = await r.TextAsync();
                                Interlocked.CompareExchange(ref bnsiJson, text, null);
                                Signal();
                            } catch { }
                        });
                    }
                } catch { }
            };
            target.Request += (_, r) => {
                try {
                    if (r.Url.Contains(".userplay.live") && r.Url.Contains(".m3u8") && masterUrl == null) {
                        masterUrl = r.Url;
                        r.Headers.TryGetValue("authorizations", out var auth);
                        r.Headers.TryGetValue("accepts-controls", out var ac);
                        authorizations = auth;
                        acceptsControls = ac;
                        Signal();
                    }
                } catch { }
            };

            try {
                var wrapperUrl = await EnsureWrapperAsync(url, cancellationToken);
                await target.GotoAsync(wrapperUrl, new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 45000 });
                // nudge autoplay in the framed player so it fetches the master (which carries the
                // session headers); the master fetch can also happen on its own
                for (var i = 0; i < 5; i++) {
                    await Task.Delay(1200, cancellationToken);
                    try {
                        var frame = target.Frames.FirstOrDefault(f => f.Url.Contains("allarknow", StringComparison.OrdinalIgnoreCase));
                        if (frame != null) {
                            await frame.EvaluateAsync("() => { const v = document.querySelector('video'); if (v) { v.muted = true; v.play().catch(() => {}); } }");
                        }
                    } catch { }
                    if (bnsiJson != null && authorizations != null) { break; }
                }
                // let the player boot: ws connect + /stat + /bnsi + master fetch
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                cts.CancelAfter(25000);
                try { await tcs.Task.WaitAsync(cts.Token); } catch (OperationCanceledException) { }
                // grace: the master fetch can lag the /bnsi response by a beat
                for (var i = 0; i < 10 && (bnsiJson == null || authorizations == null); i++) {
                    await Task.Delay(300, cancellationToken);
                }
            } finally {
                target.WebSocket -= OnWebSocket;
            }

            if (string.IsNullOrWhiteSpace(bnsiJson)) {
                throw new InvalidOperationException("Alloha: /bnsi returned no payload");
            }

            var bnsi = JsonSerializer.Deserialize<AllohaBnsi>(bnsiJson, JsonSerializerOptions.Web);
            var session = new AllohaSession {
                Sid = wsSid,
                EdgeHash = edgeHash,
                HlsSource = bnsi?.HlsSource ?? [],
                Authorizations = authorizations,
                AcceptsControls = acceptsControls,
                Referer = url,
                MasterUrl = masterUrl
            };
            lastSession = session;
            return session;
        }

        async Task<IPage> GetPageAsync() {
            await browserLock.WaitAsync();
            try {
                if (page != null) { return page; }
                pw ??= await Playwright.CreateAsync();
                browser ??= await pw.Chromium.LaunchAsync(new BrowserTypeLaunchOptions {
                    Channel = "msedge",
                    Headless = true,
                    Args = ["--no-sandbox", "--disable-gpu", "--autoplay-policy=no-user-gesture-required"]
                });
                var ctx = await browser.NewContextAsync(new BrowserNewContextOptions {
                    UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36",
                    ViewportSize = new() { Width = 1280, Height = 720 },
                    IgnoreHTTPSErrors = true
                });
                page = await ctx.NewPageAsync();
                return page;
            } finally {
                browserLock.Release();
            }
        }

        // serve the iframe wrapper on a local port and point the page at it; the wrapper src is
        // swapped per mint so one listener serves every title
        async Task<string> EnsureWrapperAsync(string playerUrl, CancellationToken cancellationToken) {
            wrapperSrc = playerUrl;
            await wrapperLock.WaitAsync(cancellationToken);
            try {
                if (wrapperListener != null) { return wrapperUrl; }
                for (var port = 28765; port <= 28775; port++) {
                    var listener = new HttpListener();
                    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    try {
                        listener.Start();
                        wrapperListener = listener;
                        wrapperUrl = $"http://127.0.0.1:{port}/";
                        _ = Task.Run(() => AcceptWrapperAsync(listener));
                        return wrapperUrl;
                    } catch (HttpListenerException) {
                        // port taken - try the next one
                    }
                }
                throw new InvalidOperationException("Alloha: no free port for the player wrapper");
            } finally {
                wrapperLock.Release();
            }
        }

        async Task AcceptWrapperAsync(HttpListener listener) {
            while (listener.IsListening) {
                HttpListenerContext context;
                try {
                    context = await listener.GetContextAsync();
                } catch {
                    return;
                }

                var html = "<html><head><style>html,body{margin:0;height:100%;background:#000}"
                    + "iframe{width:100%;height:100%;border:0}</style></head><body>"
                    + $"<iframe src=\"{wrapperSrc}\" allow=\"autoplay; encrypted-media\"></iframe></body></html>";
                var body = Encoding.UTF8.GetBytes(html);
                context.Response.ContentType = "text/html";
                context.Response.ContentLength64 = body.Length;
                try {
                    await context.Response.OutputStream.WriteAsync(body);
                } catch { }
                context.Response.Close();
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
            // master fetch carries them, so replay them verbatim
            request.Headers.TryAddWithoutValidation("Origin", playerHost);
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
            if (!string.IsNullOrWhiteSpace(session.Authorizations)) {
                request.Headers.TryAddWithoutValidation("authorizations", session.Authorizations);
            }
            if (!string.IsNullOrWhiteSpace(session.AcceptsControls)) {
                request.Headers.TryAddWithoutValidation("accepts-controls", session.AcceptsControls);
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
            public string? Sid { get; set; }
            public string? EdgeHash { get; set; }
            public AllohaHlsSource[] HlsSource { get; set; } = [];
            public string? Authorizations { get; set; }
            public string? AcceptsControls { get; set; }
            public string? Referer { get; set; }
            public string? MasterUrl { get; set; }
        }
    }
}
