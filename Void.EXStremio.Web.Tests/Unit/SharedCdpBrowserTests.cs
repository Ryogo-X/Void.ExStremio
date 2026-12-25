using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Cdp;

namespace Void.EXStremio.Web.Tests.Unit {
    // Tests for the shared cdp browser: env resolution, idle shutdown + respawn, tab
    // isolation and closing. The browser tests launch a real headless edge (this machine
    // has one); they share a class so xunit runs them sequentially (env vars are global).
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

            await p1.NavigateAsync("data:text/html,MARKER-AAA", null, default);
            await p2.NavigateAsync("data:text/html,MARKER-BBB", null, default);

            var h1 = await p1.WaitForHtmlAsync(h => h.Contains("MARKER-AAA"), TimeSpan.FromSeconds(15), default);
            var h2 = await p2.WaitForHtmlAsync(h => h.Contains("MARKER-BBB"), TimeSpan.FromSeconds(15), default);

            Assert.NotNull(h1);
            Assert.NotNull(h2);
            Assert.DoesNotContain("MARKER-BBB", h1);
            Assert.DoesNotContain("MARKER-AAA", h2);

            await p1.DisposeAsync();
            await p2.DisposeAsync();
        }
    }
}