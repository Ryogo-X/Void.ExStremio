using System.Text.Json;

namespace Void.EXStremio.Web.Providers.Cdp {
    // A page lease on the shared browser: one tab (target) with its own flattened cdp session.
    // Disposing the lease closes just this tab - the browser process outlives it.
    class CdpPage : IAsyncDisposable {
        readonly SharedCdpBrowser browser;
        readonly string sessionId;

        public string TargetId { get; }
        internal string SessionId => sessionId;

        // cdp events for this session (method, params) - the browser's receive loop fires these
        public event Action<string, JsonElement>? Event;

        internal void RaiseEvent(string method, JsonElement args) {
            Event?.Invoke(method, args);
        }

        internal CdpPage(SharedCdpBrowser browser, string sessionId, string targetId) {
            this.browser = browser;
            this.sessionId = sessionId;
            TargetId = targetId;
        }

        public Task<JsonDocument> SendAsync(string method, object? @params = null) {
            return browser.SendAsync(sessionId, method, @params);
        }

        // navigates the page; the referer makes the target look like it was opened from the
        // given page (the session-scoped headers apply to every request this tab makes)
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
                browser.Logger.LogDebug("[CDP] page: html evaluate failed: {Message}", e.Message);
                return null;
            }
        }

        public async Task EvaluateAsync(string expression) {
            try {
                await SendAsync("Runtime.evaluate", new { expression, returnByValue = true });
            } catch (Exception e) when (e is TimeoutException or InvalidOperationException) {
                browser.Logger.LogDebug("[CDP] page: evaluate failed: {Message}", e.Message);
            }
        }

        public Task AddScriptOnNewDocumentAsync(string source) {
            return SendAsync("Page.addScriptToEvaluateOnNewDocument", new { source });
        }

        public async ValueTask DisposeAsync() {
            try { await SendAsync("Target.closeTarget", new { targetId = TargetId }); } catch { }
            browser.PageReleased(this);
        }
    }
}