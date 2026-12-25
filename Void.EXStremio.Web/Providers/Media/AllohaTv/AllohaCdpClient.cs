using System.Collections.Concurrent;
using System.Text.Json;
using Void.EXStremio.Web.Providers.Cdp;

namespace Void.EXStremio.Web.Providers.Media.AllohaTv {
    // Loads the Alloha TV player page in a tab of the shared browser and captures the /bnsi
    // response containing the edge blob urls. The player must run inside an https iframe
    // (top-level navigation is frame-guarded), so the tab gets an about:blank parent with the
    // player injected; the /bnsi hook runs in every execution context the page tree creates -
    // the response lands in whichever frame actually makes the call.
    class AllohaCdpClient : IAsyncDisposable {
        readonly CdpPage page;
        readonly string playerHost;
        // every execution context the page tree creates (about:blank parent, player iframe,
        // nested source iframe) - the /bnsi hook runs in all of them, so poll them all
        readonly ConcurrentDictionary<int, byte> contextIds = new();

        AllohaCdpClient(CdpPage page, string playerHost) {
            this.page = page;
            this.playerHost = playerHost;
        }

        public static async Task<AllohaCdpClient?> LaunchAsync(SharedCdpBrowser browser, string playerUrl, string bearer, CancellationToken cancellationToken = default) {
            var page = await browser.AcquirePageAsync(cancellationToken);
            if (page == null) { return null; }

            var playerHost = new Uri(playerUrl).Host;
            var client = new AllohaCdpClient(page, playerHost);

            try {
                await page.SendAsync("Network.setExtraHTTPHeaders", new {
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
                await page.AddScriptOnNewDocumentAsync(hookScript);

                page.Event += (method, p) => {
                    try {
                        if (method == "Runtime.executionContextCreated") {
                            var ctx = p.GetProperty("context");
                            client.contextIds.TryAdd(ctx.GetProperty("id").GetInt32(), 0);
                        }
                    } catch { }
                };

                // the player must run inside an https iframe (top-level navigation is frame-guarded)
                await page.NavigateAsync("about:blank", null, cancellationToken);
                await Task.Delay(1000, cancellationToken);
                await page.EvaluateAsync($"document.body.style.margin='0';document.body.style.background='#000';document.body.innerHTML='<iframe src=\"{playerUrl}\" style=\"width:1280px;height:720px;border:0\"></iframe>';");
            } catch {
                // the client never reaches its caller - release the tab so the shared
                // browser's idle-shutdown counter stays truthful
                await page.DisposeAsync();
                throw;
            }

            return client;
        }

        // returns the captured /bnsi request line (method, url, headers incl. Borth, body), or empty
        public async Task<string> GetBnsiRequestAsync() {
            foreach (var ctxId in contextIds.Keys) {
                try {
                    var r = await page.SendAsync("Runtime.evaluate", new {
                        contextId = ctxId,
                        expression = "window.__bnsiReq || ''",
                        returnByValue = true
                    });
                    var value = r.RootElement.GetProperty("result").GetProperty("result").GetProperty("value");
                    if (value.ValueKind != JsonValueKind.String) { continue; }
                    var s = value.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) { return s; }
                } catch { }
            }
            return "";
        }

        public async ValueTask DisposeAsync() {
            // closes just this tab - the shared browser outlives it
            await page.DisposeAsync();
        }
    }
}