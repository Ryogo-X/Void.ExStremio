using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Void.EXStremio.Web.Providers.Media.Zetflix {
    // Drives a headless Edge instance via raw CDP (browser-level websocket + flattened session),
    // the same skeleton as AllohaCdpClient. Zetflix needs a real browser for two reasons: the
    // obrut.show embed sits behind the DDoS-Guard "invisible" wall (the wsdk.js fingerprint ->
    // /include/collect -> wd_approval cookie cycle only completes in a browser), and the
    // videodb.php fallback page is packed js that only yields its Playerjs config once executed.
    class ZetflixCdpClient : IAsyncDisposable {
        readonly Process proc;
        readonly string profileDir;
        readonly bool deleteProfileOnDispose;
        readonly ILogger logger;
        readonly ConcurrentDictionary<int, TaskCompletionSource<JsonDocument>> outputs = new();
        // assigned by ConnectAsync, which LaunchAsync always runs before the client is used
        ClientWebSocket? ws;
        int msgId;
        string? sessionId;
        CancellationTokenRegistration cancellationRegistration;

        ZetflixCdpClient(Process proc, string profileDir, bool deleteProfileOnDispose, ILogger logger) {
            this.proc = proc;
            this.profileDir = profileDir;
            this.deleteProfileOnDispose = deleteProfileOnDispose;
            this.logger = logger;
        }

        static string? FindEdge() {
            var env = Environment.GetEnvironmentVariable("ZETFLIX_EDGE_PATH");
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

        public static async Task<ZetflixCdpClient?> LaunchAsync(ILogger logger, CancellationToken cancellationToken = default) {
            var edgePath = FindEdge();
            if (edgePath == null) { return null; }

            var profileDir = Path.Combine(Path.GetTempPath(), "zetflix-edge-" + Guid.NewGuid().ToString("N"));
            // port 0 lets the browser pick a free port itself (reported via DevToolsActivePort) - no pick-then-bind race
            var psi = new ProcessStartInfo(edgePath, $"--headless=new --remote-debugging-port=0 --remote-allow-origins=* --user-data-dir={profileDir} --no-first-run --no-default-browser-check --disable-extensions --disable-gpu --no-proxy-server --no-sandbox --disable-dev-shm-usage --autoplay-policy=no-user-gesture-required --window-size=1280,720 about:blank") {
                UseShellExecute = false
            };
            var proc = Process.Start(psi)!;

            var client = new ZetflixCdpClient(proc, profileDir, true, logger);
            // a cancelled request tears the whole browser tree down; the registration is disposed with the client
            client.cancellationRegistration = cancellationToken.Register(() => { try { proc.Kill(true); } catch { } });
            try {
                await client.ConnectAsync(profileDir, cancellationToken);
            } catch {
                // don't orphan the browser (or the registration) when the connect fails
                await client.DisposeAsync();
                throw;
            }
            return client;
        }

        async Task ConnectAsync(string profileDir, CancellationToken cancellationToken) {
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
            await SendAsync("Page.enable");
        }

        // navigates the page; the referer makes the embed look like it was opened from the
        // zet-flix player page (the obrut wall's cookie flow expects that context)
        public async Task NavigateAsync(string url, string? referer, CancellationToken cancellationToken = default) {
            if (!string.IsNullOrWhiteSpace(referer)) {
                await SendAsync("Network.setExtraHTTPHeaders", new { headers = new Dictionary<string, string> { ["Referer"] = referer } });
            }
            await SendAsync("Page.navigate", new { url });
        }

        // polls the document html until the predicate matches; null when the timeout passes
        public async Task<string?> WaitForHtmlAsync(Func<string, bool> predicate, TimeSpan timeout, CancellationToken cancellationToken = default) {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline) {
                await Task.Delay(1000, cancellationToken);
                var html = await HtmlAsync();
                if (!string.IsNullOrEmpty(html) && predicate(html)) { return html; }
            }
            return null;
        }

        public async Task<string?> HtmlAsync() {
            try {
                var r = await SendAsync("Runtime.evaluate", new { expression = "document.documentElement.outerHTML", returnByValue = true });
                return r.RootElement.GetProperty("result").GetProperty("result").GetProperty("value").GetString();
            } catch (Exception e) when (e is TimeoutException or InvalidOperationException) {
                logger.LogDebug("[ZETFLIX] cdp: html evaluate failed: {Message}", e.Message);
                return null;
            }
        }

        public async Task EvaluateAsync(string expression) {
            try {
                await SendAsync("Runtime.evaluate", new { expression, returnByValue = true });
            } catch (Exception e) when (e is TimeoutException or InvalidOperationException) {
                logger.LogDebug("[ZETFLIX] cdp: evaluate failed: {Message}", e.Message);
            }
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
                    if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id) && outputs.TryRemove(id, out var tcs)) {
                        tcs.TrySetResult(doc);
                    }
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