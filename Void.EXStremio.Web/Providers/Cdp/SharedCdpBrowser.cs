using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Void.EXStremio.Web.Providers.Cdp {
    // One headless edge shared by every browser-dependent provider: lazy-launched on first
    // use, kept alive with a persistent profile (so site cookies - e.g. zetflix's wd_approval -
    // survive across requests), each request gets a CdpPage lease (its own tab + flattened
    // session) that closes with the request. Idles out after 8h without open pages; a dead
    // websocket (crash) marks the browser dead and the next acquire respawns it.
    class SharedCdpBrowser : IHostedService, IAsyncDisposable {
        // idle shutdown: no open pages for this long -> kill the process, respawn on next acquire
        static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromHours(8);
        // a response that never arrives (dead websocket) must not hang the caller forever
        static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);

        readonly ILogger logger;
        readonly TimeSpan idleTimeout;
        readonly SemaphoreSlim launchGate = new(1, 1);
        readonly ConcurrentDictionary<string, CdpPage> pages = new();
        readonly ConcurrentDictionary<int, TaskCompletionSource<JsonDocument>> outputs = new();

        Process? proc;
        ClientWebSocket? ws;
        int msgId;
        int deadFlag;
        Timer? idleTimer;
        int openPages;

        internal ILogger Logger => logger;
        internal int ProcessId => proc?.Id ?? -1;

        public SharedCdpBrowser(ILogger<SharedCdpBrowser> logger, TimeSpan? idleTimeout = null) {
            this.logger = logger;
            this.idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        }

        // edge binary: generic override first, then the per-provider ones, then the candidates
        internal static string? ResolveEdgePath() {
            foreach (var env in new[] { "VOID_CDP_EDGE_PATH", "ZETFLIX_EDGE_PATH", "ALLOHA_EDGE_PATH" }) {
                var value = Environment.GetEnvironmentVariable(env);
                if (!string.IsNullOrWhiteSpace(value) && File.Exists(value)) { return value; }
            }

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

        // persistent profile: ALLOHA_EDGE_PROFILE keeps its old meaning, otherwise a fixed
        // temp dir - never deleted, so cookies survive browser restarts
        internal static string ResolveProfileDir() {
            var env = Environment.GetEnvironmentVariable("ALLOHA_EDGE_PROFILE");
            return !string.IsNullOrWhiteSpace(env) ? env : Path.Combine(Path.GetTempPath(), "void-cdp-edge");
        }

        public Task<CdpPage?> AcquirePageAsync(CancellationToken cancellationToken = default) {
            if (ResolveEdgePath() == null) { return Task.FromResult<CdpPage?>(null); }
            return AcquireCoreAsync(cancellationToken);
        }

        async Task<CdpPage?> AcquireCoreAsync(CancellationToken cancellationToken) {
            await launchGate.WaitAsync(cancellationToken);
            try {
                await EnsureLaunchedAsync(cancellationToken);

                var created = await SendAsync(null, "Target.createTarget", new { url = "about:blank" });
                var targetId = created.RootElement.GetProperty("result").GetProperty("targetId").GetString()!;
                var att = await SendAsync(null, "Target.attachToTarget", new { targetId, flatten = true });
                var sessionId = att.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;

                var page = new CdpPage(this, sessionId, targetId);
                pages[sessionId] = page;
                Interlocked.Increment(ref openPages);
                CancelIdleShutdown();

                try {
                    await page.SendAsync("Network.enable");
                    await page.SendAsync("Runtime.enable");
                    await page.SendAsync("Page.enable");
                } catch {
                    // the page never reaches a caller - release it so the idle shutdown
                    // counter stays truthful (PageReleased unregisters + decrements)
                    await page.DisposeAsync();
                    throw;
                }

                logger.LogDebug("[CDP] acquired page {TargetId} (browser pid {Pid})", targetId, ProcessId);
                return page;
            } finally {
                launchGate.Release();
            }
        }

        // launches the process + connects the browser websocket when none is alive
        async Task EnsureLaunchedAsync(CancellationToken cancellationToken) {
            if (proc != null && !proc.HasExited && Volatile.Read(ref deadFlag) == 0) { return; }

            var edgePath = ResolveEdgePath()!;
            var profileDir = ResolveProfileDir();
            // the persistent profile survives hard kills - drop the stale port file so the
            // connect loop can't read a port the dead browser (or another process) had bound
            try { File.Delete(Path.Combine(profileDir, "DevToolsActivePort")); } catch { }
            // port 0 lets the browser pick a free port itself (reported via DevToolsActivePort)
            var psi = new ProcessStartInfo(edgePath, $"--headless=new --remote-debugging-port=0 --remote-allow-origins=* --user-data-dir={profileDir} --no-first-run --no-default-browser-check --disable-extensions --disable-gpu --no-proxy-server --no-sandbox --disable-dev-shm-usage --autoplay-policy=no-user-gesture-required --window-size=1280,720 about:blank") {
                UseShellExecute = false
            };
            proc = Process.Start(psi)!;
            Interlocked.Exchange(ref deadFlag, 0);
            logger.LogInformation("[CDP] launched shared browser (pid {Pid}, profile {Profile})", proc.Id, profileDir);

            try {
                await ConnectAsync(profileDir, cancellationToken);
            } catch {
                await KillProcessAsync();
                throw;
            }
        }

        async Task ConnectAsync(string profileDir, CancellationToken cancellationToken) {
            string? browserWsUrl = null;
            for (var i = 0; i < 60 && browserWsUrl == null; i++) {
                await Task.Delay(500, cancellationToken);
                try {
                    // the browser writes the port it actually bound to DevToolsActivePort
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
        }

        internal async Task<JsonDocument> SendAsync(string? sessionId, string method, object? @params = null) {
            var socket = ws;
            if (socket == null) { throw new InvalidOperationException("The shared browser is not connected."); }

            var id = Interlocked.Increment(ref msgId);
            var tcs = new TaskCompletionSource<JsonDocument>();
            outputs[id] = tcs;
            try {
                var obj = new Dictionary<string, object> { ["id"] = id, ["method"] = method };
                if (@params != null) { obj["params"] = @params; }
                if (sessionId != null) { obj["sessionId"] = sessionId; }
                _ = socket.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj))), WebSocketMessageType.Text, true, CancellationToken.None);

                return await tcs.Task.WaitAsync(ResponseTimeout);
            } finally {
                outputs.TryRemove(id, out _);
            }
        }

        async Task ReceiveLoopAsync() {
            var buf = new ArraySegment<byte>(new byte[1 << 20]);
            var sb = new StringBuilder();
            try {
                while (ws != null && ws.State == WebSocketState.Open) {
                    WebSocketReceiveResult res;
                    sb.Clear();
                    do {
                        res = await ws.ReceiveAsync(buf, CancellationToken.None);
                        sb.Append(Encoding.UTF8.GetString(buf.Array!, 0, res.Count));
                    } while (!res.EndOfMessage);

                    var doc = JsonDocument.Parse(sb.ToString());
                    var root = doc.RootElement;
                    try {
                        if (root.TryGetProperty("id", out var idProp) && idProp.TryGetInt32(out var id) && outputs.TryRemove(id, out var tcs)) {
                            tcs.TrySetResult(doc);
                            continue;
                        }
                        if (!root.TryGetProperty("method", out var m)) { continue; }
                        var method = m.GetString()!;
                        var p = root.TryGetProperty("params", out var pp) ? pp : default;

                        // session events go to the owning page; browser-level events are ignored
                        if (root.TryGetProperty("sessionId", out var sidProp) && sidProp.TryGetString(out var sid) && pages.TryGetValue(sid, out var page)) {
                            page.RaiseEvent(method, p);
                        }
                    } catch { }
                }
            } catch { }

            // the websocket died - the browser is gone (crash or idle shutdown raced us)
            MarkDead();
        }

        // kills the process and forgets the connection; the next acquire respawns. The close
        // goes through cdp first so the profile (cookie jar) is flushed to disk - a hard kill
        // loses uncommitted cookie writes.
        void MarkDead() {
            logger.LogDebug("[CDP] browser dead (pid {Pid}) - next acquire respawns", ProcessId);
            // the dying generation is captured out first: an acquire interleaving during the
            // flush grace window launches a replacement that this teardown must not kill
            var dying = Interlocked.Exchange(ref proc, null);
            var dyingWs = Interlocked.Exchange(ref ws, null);
            Interlocked.Exchange(ref deadFlag, 1);
            _ = ShutdownAsync(dying, dyingWs);
        }

        async Task ShutdownAsync(Process? dying, ClientWebSocket? dyingWs) {
            try {
                if (dyingWs != null && dyingWs.State == WebSocketState.Open) {
                    var id = Interlocked.Increment(ref msgId);
                    var obj = new Dictionary<string, object> { ["id"] = id, ["method"] = "Browser.close" };
                    _ = dyingWs.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj))), WebSocketMessageType.Text, true, CancellationToken.None);
                    // give the browser a moment to flush the profile and exit on its own
                    await Task.Delay(1500);
                }
            } catch { }
            try { if (dying != null && !dying.HasExited) { dying.Kill(true); } } catch { }
            try { dyingWs?.Dispose(); } catch { }
        }

        // the socket is exchanged out first so an acquire interleaving here can't have its
        // freshly connected socket nulled by this teardown
        async Task KillProcessAsync() {
            var p = Interlocked.Exchange(ref proc, null);
            var dyingWs = Interlocked.Exchange(ref ws, null);
            try { if (p != null && !p.HasExited) { p.Kill(true); } } catch { }
            try { dyingWs?.Dispose(); } catch { }
        }

        // test hook: simulate a crash
        internal void KillProcess() => MarkDead();

        // called by a page on dispose: with no pages open the idle shutdown timer starts
        internal void PageReleased(CdpPage page) {
            pages.TryRemove(page.SessionId, out _);
            if (Interlocked.Decrement(ref openPages) <= 0) {
                lock (this) {
                    idleTimer?.Dispose();
                    idleTimer = new Timer(_ => MarkDead(), null, idleTimeout, Timeout.InfiniteTimeSpan);
                }
            }
        }

        void CancelIdleShutdown() {
            lock (this) {
                idleTimer?.Dispose();
                idleTimer = null;
            }
        }

        // IHostedService - the browser lives for the app's lifetime, dies on shutdown
        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task StopAsync(CancellationToken cancellationToken) {
            CancelIdleShutdown();
            await KillProcessAsync();
        }

        public async ValueTask DisposeAsync() {
            CancelIdleShutdown();
            await KillProcessAsync();
            await Task.CompletedTask;
        }
    }

    static class JsonElementExtensions {
        public static bool TryGetString(this JsonElement element, out string value) {
            if (element.ValueKind == JsonValueKind.String) { value = element.GetString()!; return true; }
            value = string.Empty;
            return false;
        }
    }
}