using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Void.EXStremio.Web.Providers.Media.AllohaTv {
    // Drives a headless Edge instance via raw CDP (browser-level websocket + flattened session)
    // to load the Alloha TV player page and capture the /bnsi response containing the edge blob urls.
    class AllohaCdpClient : IAsyncDisposable {
        readonly Process proc;
        readonly string profileDir;
        readonly bool deleteProfileOnDispose;
        readonly string playerHost;
        readonly ILogger logger;
        readonly ConcurrentDictionary<int, TaskCompletionSource<JsonDocument>> outputs = new();
        // assigned by ConnectAsync, which LaunchAsync always runs before the client is used
        ClientWebSocket? ws;
        int msgId;
        string? sessionId;
        // every execution context the page tree creates (about:blank parent, player iframe,
        // nested source iframe) - the /bnsi hook runs in all of them, the response lands in
        // whichever frame actually makes the call, so poll them all
        readonly ConcurrentDictionary<int, byte> contextIds = new();
        CancellationTokenRegistration cancellationRegistration;

        AllohaCdpClient(Process proc, string profileDir, string playerHost, bool deleteProfileOnDispose, ILogger logger) {
            this.proc = proc;
            this.profileDir = profileDir;
            this.playerHost = playerHost;
            this.deleteProfileOnDispose = deleteProfileOnDispose;
            this.logger = logger;
        }

        static string? FindEdge() {
            var env = Environment.GetEnvironmentVariable("ALLOHA_EDGE_PATH");
            if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) { return env; }

            var candidates = new[] {
                @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
                @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
                "/usr/bin/microsoft-edge-stable",
                "/usr/bin/microsoft-edge",
                "/usr/bin/chromium",
                "/usr/bin/chromium-browser",
                "/usr/bin/google-chrome-stable",
                "/usr/bin/google-chrome",
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        public static async Task<AllohaCdpClient?> LaunchAsync(string playerUrl, string bearer, ILogger logger, CancellationToken cancellationToken = default) {
            var edgePath = FindEdge();
            if (edgePath == null) { return null; }

            var envProfile = Environment.GetEnvironmentVariable("ALLOHA_EDGE_PROFILE");
            var persistentProfile = !string.IsNullOrWhiteSpace(envProfile);
            var profileDir = persistentProfile ? envProfile! : Path.Combine(Path.GetTempPath(), "alloha-edge-" + Guid.NewGuid().ToString("N"));
            // port 0 lets the browser pick a free port itself (reported via DevToolsActivePort) - no pick-then-bind race
            var psi = new ProcessStartInfo(edgePath, $"--headless=new --remote-debugging-port=0 --remote-allow-origins=* --user-data-dir={profileDir} --no-first-run --no-default-browser-check --disable-extensions --disable-gpu --no-proxy-server --no-sandbox --disable-dev-shm-usage --autoplay-policy=no-user-gesture-required --window-size=1280,720 about:blank") {
                UseShellExecute = false
            };
            var proc = Process.Start(psi)!;

            var playerHost = new Uri(playerUrl).Host;
            var client = new AllohaCdpClient(proc, profileDir, playerHost, !persistentProfile, logger);
            // a cancelled request tears the whole browser tree down; the registration is disposed with the client
            client.cancellationRegistration = cancellationToken.Register(() => { try { proc.Kill(true); } catch { } });
            try {
                await client.ConnectAsync(profileDir, playerUrl, bearer, cancellationToken);
            } catch {
                // don't orphan the browser (or the registration) when the connect fails
                await client.DisposeAsync();
                throw;
            }
            return client;
        }

        async Task ConnectAsync(string profileDir, string playerUrl, string bearer, CancellationToken cancellationToken) {
            string? browserWsUrl = null;
            for (var i = 0; i < 60 && browserWsUrl == null; i++) {
                await Task.Delay(500, cancellationToken);
                try {
                    // the browser writes the port it actually bound to DevToolsActivePort (remote-debugging-port=0)
                    var port = (await File.ReadAllLinesAsync(Path.Combine(profileDir, "DevToolsActivePort"), cancellationToken))[0];
                    using var hc = new HttpClient();
                    var json = await hc.GetStringAsync($"http://127.0.0.1:{port}/json/version");
                    using var doc = JsonDocument.Parse(json);
                    browserWsUrl = doc.RootElement.GetProperty("webSocketDebuggerUrl").GetString();
                } catch { }
            }
            if (browserWsUrl == null) { throw new TimeoutException("Edge DevTools endpoint did not come up."); }

            ws = new ClientWebSocket();
            ws.Options.SetRequestHeader("Origin", "http://127.0.0.1");
            await ws.ConnectAsync(new Uri(browserWsUrl), cancellationToken);
            _ = Task.Run(ReceiveLoopAsync);

            // discover the page target and attach with a flattened session
            await SendAsync("Target.setDiscoverTargets", new { discover = true });
            string? targetId = null;
            for (var i = 0; i < 40 && targetId == null; i++) {
                await Task.Delay(250, cancellationToken);
                var r = await SendAsync("Target.getTargets");
                foreach (var t in r.RootElement.GetProperty("result").GetProperty("targetInfos").EnumerateArray()) {
                    if (t.GetProperty("type").GetString() == "page") { targetId = t.GetProperty("targetId").GetString(); break; }
                }
            }
            if (targetId == null) { throw new TimeoutException("No page target found."); }

            var att = await SendAsync("Target.attachToTarget", new { targetId, flatten = true });
            sessionId = att.RootElement.GetProperty("result").GetProperty("sessionId").GetString();

            await SendAsync("Network.enable");
            await SendAsync("Runtime.enable");
            await SendAsync("Page.enable");
            await SendAsync("Network.setExtraHTTPHeaders", new {
                headers = new {
                    Authorization = $"Bearer {bearer}",
                    Referer = "https://alloha.tv/",
                    // the borth middleware 404s /bnsi requests whose Origin doesn't match the
                    // player host; same-origin XHRs from the player page carry no Origin header,
                    // so set it explicitly
                    Origin = $"https://{playerHost}"
                }
            });

            // capture the /bnsi XHR request inside the player iframe (the player's own response
            // 404s - the page config blob it signs with is stale/wrong-host - so only the
            // request is useful: its Borth header carries the per-host prefix)
            const string hookScript = @"
(function(){
  try {
    window.__bnsiReq = '';
    var oo = XMLHttpRequest.prototype.open;
    var os = XMLHttpRequest.prototype.send;
    var osh = XMLHttpRequest.prototype.setRequestHeader;
    XMLHttpRequest.prototype.open = function(m, u){ this.__u = String(u); this.__m = String(m); this.__h = {}; return oo.apply(this, arguments); };
    XMLHttpRequest.prototype.setRequestHeader = function(k, v){ try { this.__h[String(k)] = String(v); } catch(e){} return osh.apply(this, arguments); };
    XMLHttpRequest.prototype.send = function(body){
      var self = this;
      if (this.__u && this.__u.indexOf('/bnsi') >= 0) {
        try { window.__bnsiReq = 'REQ ' + self.__m + ' ' + self.__u + ' HDR ' + JSON.stringify(self.__h) + ' BODY ' + String(body); } catch(e){}
      }
      return os.apply(this, arguments);
    };
  } catch(e) {}
})();
";
            await SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source = hookScript });

            // the player must run inside an https iframe (top-level navigation is frame-guarded)
            await SendAsync("Page.navigate", new { url = "about:blank" });
            await Task.Delay(1000, cancellationToken);
            await SendAsync("Runtime.evaluate", new {
                expression = $"document.body.style.margin='0';document.body.style.background='#000';document.body.innerHTML='<iframe src=\"{playerUrl}\" style=\"width:1280px;height:720px;border:0\"></iframe>';"
            });
        }

        // returns the captured /bnsi request line (method, url, headers incl. Borth, body), or empty
        public async Task<string> GetBnsiRequestAsync() {
            foreach (var ctxId in contextIds.Keys) {
                var r = await SendAsync("Runtime.evaluate", new {
                    contextId = ctxId,
                    expression = "window.__bnsiReq || ''",
                    returnByValue = true
                });
                try {
                    var value = r.RootElement.GetProperty("result").GetProperty("result").GetProperty("value");
                    if (value.ValueKind != JsonValueKind.String) { continue; }
                    var s = value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) { return s; }
                } catch { }
            }
            return "";
        }

        // a response that never arrives (dead websocket) must not hang the caller forever
        static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);

        async Task<JsonDocument> SendAsync(string method, object? @params = null) {
            var id = Interlocked.Increment(ref msgId);
            var tcs = new TaskCompletionSource<JsonDocument>();
            outputs[id] = tcs;
            var obj = new Dictionary<string, object> { ["id"] = id, ["method"] = method };
            if (@params != null) { obj["params"] = @params; }
            if (sessionId != null) { obj["sessionId"] = sessionId; }
            _ = ws!.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj))), WebSocketMessageType.Text, true, CancellationToken.None);

            try {
                return await tcs.Task.WaitAsync(ResponseTimeout);
            } finally {
                outputs.TryRemove(id, out _);
            }
        }

        async Task ReceiveLoopAsync() {
            var buf = new byte[1 << 20];
            var sb = new StringBuilder();
            try {
                while (ws!.State == WebSocketState.Open) {
                    WebSocketReceiveResult res;
                    sb.Clear();
                    do {
                        res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), CancellationToken.None);
                        sb.Append(Encoding.UTF8.GetString(buf, 0, res.Count));
                    } while (!res.EndOfMessage);

                    var doc = JsonDocument.Parse(sb.ToString());
                    var root = doc.RootElement;
                    try {
                        if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id) && outputs.TryRemove(id, out var tcs)) {
                            tcs.TrySetResult(doc);
                            continue;
                        }
                        if (!root.TryGetProperty("method", out var m)) { continue; }
                        var method = m.GetString();
                        var p = root.TryGetProperty("params", out var pp) ? pp : default;

                        if (method == "Runtime.executionContextCreated") {
                            var ctx = p.GetProperty("context");
                            var ctxOrigin = ctx.TryGetProperty("origin", out var co) ? co.GetString() : "";
                            logger.LogDebug("[CDP] ctx origin={Origin} id={Id} playerHost={PlayerHost}", ctxOrigin, ctx.GetProperty("id").GetInt32(), playerHost);
                            contextIds.TryAdd(ctx.GetProperty("id").GetInt32(), 0);
                        } else if (method == "Network.requestWillBeSent") {
                            var reqUrl = p.GetProperty("request").GetProperty("url").GetString()!;
                            if (!reqUrl.StartsWith("data:")) { logger.LogDebug("[CDP] req {Url}", reqUrl.Substring(0, Math.Min(150, reqUrl.Length))); }
                            if (reqUrl.Contains("bnsi")) { logger.LogDebug("[CDP] REQ FULL {Request}", p.GetProperty("request").GetRawText()); }
                        } else if (method == "Network.responseReceived") {
                            var respUrl = p.GetProperty("response").GetProperty("url").GetString()!;
                            var status = p.GetProperty("response").GetProperty("status").GetInt32();
                            if (respUrl.Contains("bnsi") || respUrl.Contains("stat")) { logger.LogDebug("[CDP] resp {Status} {Url}", status, respUrl.Substring(0, Math.Min(120, respUrl.Length))); }
                        }
                    } catch { }
                }
            } catch { }
        }

        public async ValueTask DisposeAsync() {
            // disposing the default registration is a no-op
            cancellationRegistration.Dispose();
            try { ws?.Dispose(); } catch { }
            try { proc.Kill(true); } catch { }
            if (deleteProfileOnDispose) { try { Directory.Delete(profileDir, true); } catch { } }
            await Task.CompletedTask;
        }
    }
}