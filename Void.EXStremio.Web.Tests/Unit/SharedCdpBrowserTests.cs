using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Cdp;
using Void.EXStremio.Web.Providers.Media.AllohaTv;

namespace Void.EXStremio.Web.Tests.Unit {
    // Tests for the shared cdp browser: env resolution, idle shutdown + respawn, tab
    // isolation and closing. The browser tests launch a real headless edge (this machine
    // has one); they share a class so xunit runs them sequentially (env vars are global).
    // The collection keeps them out of parallel with AllohaCdpClientTests - two edge
    // instances on the same default profile fight over the profile lock.
    [Collection("CdpBrowser")]
    public class SharedCdpBrowserTests {
        static readonly ILogger<SharedCdpBrowser> Logger = NullLogger<SharedCdpBrowser>.Instance;

        [Fact]
        public void ResolveEdgePath_PrefersVoidCdpEnv() {
            var tmp = Path.GetTempFileName();
            try {
                Environment.SetEnvironmentVariable("VOID_CDP_EDGE_PATH", tmp);
                Assert.Equal(tmp, SharedCdpBrowser.ResolveEdgePath());

                Environment.SetEnvironmentVariable("VOID_CDP_EDGE_PATH", null);
                // this machine has edge/chromium installed - the candidate list finds one
                Assert.NotNull(SharedCdpBrowser.ResolveEdgePath());
            } finally {
                Environment.SetEnvironmentVariable("VOID_CDP_EDGE_PATH", null);
                File.Delete(tmp);
            }
        }

        [Fact]
        public void ResolveProfileDir_UsesAllohaEnv() {
            var custom = Path.Combine(Path.GetTempPath(), "custom-cdp-profile");
            try {
                Environment.SetEnvironmentVariable("ALLOHA_EDGE_PROFILE", custom);
                Assert.Equal(custom, SharedCdpBrowser.ResolveProfileDir());

                Environment.SetEnvironmentVariable("ALLOHA_EDGE_PROFILE", null);
                Assert.Equal(Path.Combine(Path.GetTempPath(), "void-cdp-edge"), SharedCdpBrowser.ResolveProfileDir());
            } finally {
                Environment.SetEnvironmentVariable("ALLOHA_EDGE_PROFILE", null);
            }
        }

        [Fact]
        public async Task Acquire_Release_Respawns_AfterIdleShutdown() {
            await using var browser = new SharedCdpBrowser(Logger, TimeSpan.FromSeconds(1));

            var page1 = await browser.AcquirePageAsync(default);
            Assert.NotNull(page1);
            var pid1 = browser.ProcessId;

            await page1.NavigateAsync("data:text/html,<title>t</title>hello-page1", null, default);
            var html1 = await page1.WaitForHtmlAsync(h => h.Contains("hello-page1"), TimeSpan.FromSeconds(15), default);
            Assert.NotNull(html1);

            // dispose the tab, then grab another page right away (cancels the idle timer) -
            // the disposed tab must be gone from the target list
            await page1.DisposeAsync();
            var page2 = await browser.AcquirePageAsync(default);
            Assert.NotNull(page2);
            Assert.Equal(pid1, browser.ProcessId); // same browser, no restart yet

            var targets = await page2.SendAsync("Target.getTargets");
            var targetIds = targets.RootElement.GetProperty("result").GetProperty("targetInfos")
                .EnumerateArray().Select(t => t.GetProperty("targetId").GetString()).ToList();
            Assert.DoesNotContain(page1.TargetId, targetIds);

            await page2.DisposeAsync();

            // no pages open -> the 1s idle timer fires -> the process dies -> next acquire respawns
            await Task.Delay(2500);
            var page3 = await browser.AcquirePageAsync(default);
            Assert.NotNull(page3);
            Assert.NotEqual(pid1, browser.ProcessId);

            await page3.DisposeAsync();
        }

        [Fact]
        public async Task ConcurrentPages_AreIsolated() {
            await using var browser = new SharedCdpBrowser(Logger);

            var p1 = await browser.AcquirePageAsync(default);
            var p2 = await browser.AcquirePageAsync(default);
            Assert.NotNull(p1);
            Assert.NotNull(p2);
            Assert.NotEqual(p1.TargetId, p2.TargetId);

            // each tab carries its own session-scoped referer - capture what the page actually sent
            string? referer1 = null, referer2 = null;
            p1.Event += (method, p) => {
                if (method == "Network.requestWillBeSent") {
                    try { referer1 = p.GetProperty("request").GetProperty("headers").GetProperty("Referer").GetString(); } catch { }
                }
            };
            p2.Event += (method, p) => {
                if (method == "Network.requestWillBeSent") {
                    try { referer2 = p.GetProperty("request").GetProperty("headers").GetProperty("Referer").GetString(); } catch { }
                }
            };

            await p1.NavigateAsync("data:text/html,MARKER-AAA", "https://one.example/", default);
            await p2.NavigateAsync("data:text/html,MARKER-BBB", "https://two.example/", default);

            var h1 = await p1.WaitForHtmlAsync(h => h.Contains("MARKER-AAA"), TimeSpan.FromSeconds(15), default);
            var h2 = await p2.WaitForHtmlAsync(h => h.Contains("MARKER-BBB"), TimeSpan.FromSeconds(15), default);

            Assert.NotNull(h1);
            Assert.NotNull(h2);
            Assert.DoesNotContain("MARKER-BBB", h1);
            Assert.DoesNotContain("MARKER-AAA", h2);
            Assert.Equal("https://one.example/", referer1);
            Assert.Equal("https://two.example/", referer2);

            await p1.DisposeAsync();
            await p2.DisposeAsync();
        }

        [Fact]
        public async Task CrashMidRequest_DegradesToNull_ThenRespawns() {
            await using var browser = new SharedCdpBrowser(Logger);

            var page = await browser.AcquirePageAsync(default);
            await page.NavigateAsync("data:text/html,alive", null, default);

            // the browser dies mid-request: the poll must degrade to null (not throw NRE out of
            // the dead websocket) and the next acquire must respawn
            browser.KillProcess();
            var html = await page.WaitForHtmlAsync(h => h.Contains("never-comes"), TimeSpan.FromSeconds(6), default);
            Assert.Null(html);

            var page2 = await browser.AcquirePageAsync(default);
            Assert.NotNull(page2);
            await page2.DisposeAsync();
        }

        [Fact]
        public async Task AllohaLaunch_CancelledMidLaunch_DoesNotLeakThePage() {
            await using var browser = new SharedCdpBrowser(Logger, TimeSpan.FromSeconds(1));

            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                AllohaCdpClient.LaunchAsync(browser, "https://torso-as.stloadi.live/?token_movie=x&translation=1&token=y", "bearer", cts.Token));

            // the cancelled launch must have released its tab: with no pages open the idle
            // timer fires and the next acquire gets a fresh process
            var pid = browser.ProcessId;
            var p = await browser.AcquirePageAsync(default);
            Assert.NotNull(p);
            await p.DisposeAsync();
            await Task.Delay(2500);
            var p2 = await browser.AcquirePageAsync(default);
            Assert.NotNull(p2);
            Assert.NotEqual(pid, browser.ProcessId);
            await p2.DisposeAsync();
        }

        [Fact]
        public async Task Cookies_PersistAcrossBrowserRestart() {
            var profile = Path.Combine(Path.GetTempPath(), "void-cdp-test-profile-" + Guid.NewGuid().ToString("N"));
            Environment.SetEnvironmentVariable("ALLOHA_EDGE_PROFILE", profile);
            try {
                await using var browser = new SharedCdpBrowser(Logger, TimeSpan.FromSeconds(1));

                var p1 = await browser.AcquirePageAsync(default);
                // an explicit expiry makes it a persistent cookie - session cookies (no expires)
                // die with the process; the real wd_approval carries a ~13h ttl like this one
                var setResp = await p1.SendAsync("Network.setCookie", new {
                    name = "persist_test",
                    value = "abc",
                    domain = "example.com",
                    path = "/",
                    expires = DateTimeOffset.UtcNow.AddHours(13).ToUnixTimeSeconds()
                });
                var pid = browser.ProcessId;

                // sanity: the cookie is in the jar of this generation
                var before = await p1.SendAsync("Network.getCookies", new { urls = new[] { "http://example.com/" } });
                var namesBefore = before.RootElement.GetProperty("result").GetProperty("cookies")
                    .EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
                Assert.True(namesBefore.Contains("persist_test"),
                    $"setCookie: {setResp.RootElement.GetRawText()} | getCookies: {before.RootElement.GetRawText()}");

                // the cookie jar is a sqlite file checkpointed on a delay - give it a moment
                // before the hard idle kill, or the write is lost with the process
                await Task.Delay(6000);
                await p1.DisposeAsync();

                // idle shutdown kills the generation; the profile survives on disk
                await Task.Delay(2500);
                var p2 = await browser.AcquirePageAsync(default);
                Assert.NotNull(p2);
                Assert.NotEqual(pid, browser.ProcessId);

                var cookies = await p2.SendAsync("Network.getCookies", new { urls = new[] { "http://example.com/" } });
                var names = cookies.RootElement.GetProperty("result").GetProperty("cookies")
                    .EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
                var files = Directory.Exists(profile) ? string.Join(",", Directory.GetFiles(profile, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(profile, f)).Where(f => f.Contains("Cookie", StringComparison.OrdinalIgnoreCase))) : "NO DIR";
                Assert.True(names.Contains("persist_test"), $"profile={profile} files=[{files}] raw={cookies.RootElement.GetRawText()}");

                await p2.DisposeAsync();
            } finally {
                Environment.SetEnvironmentVariable("ALLOHA_EDGE_PROFILE", null);
                try { Directory.Delete(profile, true); } catch { }
            }
        }
    }
}