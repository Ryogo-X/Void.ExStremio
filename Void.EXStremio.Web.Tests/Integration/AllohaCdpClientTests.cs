using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Cdp;
using Void.EXStremio.Web.Providers.Media.AllohaTv;
using Void.EXStremio.Web.Providers.Media.AllohaTv.Models;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration test: drives a headless Edge via raw CDP against the live Alloha player -
    // the fallback path AllohaTvCdnProvider takes for unknown player hosts. Exercises the
    // DevToolsActivePort discovery, the websocket session, the execution-context tracking and
    // the /bnsi request capture end to end, then replays the capture programmatically the way
    // AllohaTvCdnProvider does (fresh viewporti blob + the host's borth prefix - the player's
    // own xhr 404s because the page config it signs with is stale/wrong-host).
    // Requires the ALLOHA_API_KEY environment variable and a local Edge/Chromium install.
    // The collection keeps it out of parallel with SharedCdpBrowserTests - two edge
    // instances on the same default profile fight over the profile lock.
    [Collection("CdpBrowser")]
    public class AllohaCdpClientTests {
        const string ApBugAllBearer = "22c8122334d050de1bfc97bd08aa5e";
        // borth query prefix for the torso player host (mirrors AllohaTvCdnProvider.BorthQueries)
        const string TorsoPrefix = "16d16ec11725e25104c9bf39f13f3af6159c03a8ded94487f7ea1810bd34cf9a";
        const string TorsoHost = "torso-as.stloadi.live";

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task LaunchAsync_CapturesBnsiAndReplaysProgrammatically() {
            var apiKey = Environment.GetEnvironmentVariable("ALLOHA_API_KEY");

            // movie search -> token + first translation, then the provider's movie player url
            using var searchClient = new HttpClient();
            searchClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApBugAllBearer);
            var search = await searchClient.GetFromJsonAsync<AllohaTvSearchV2Response>("https://apbugall.org/v2/movies/search?kp=447301"); // Inception
            Assert.NotNull(search?.Data);
            var translation = search.Data.Translations?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Iframe));
            Assert.NotNull(translation);

            var playerUrl = $"https://{TorsoHost}/?token_movie={search.Data.Token}&translation={translation.Id}&token={apiKey}";

            // part 1: the cdp pipeline - launch, attach, hook, capture the player's /bnsi xhr
            await using var browser = new SharedCdpBrowser(NullLogger<SharedCdpBrowser>.Instance);
            await using var client = (await AllohaCdpClient.LaunchAsync(browser, playerUrl, ApBugAllBearer))!;
            Assert.NotNull(client);

            string reqLine = "";
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
            while (DateTime.UtcNow < deadline && string.IsNullOrWhiteSpace(reqLine)) {
                await Task.Delay(1500);
                reqLine = await client.GetBnsiRequestAsync();
            }
            Assert.False(string.IsNullOrWhiteSpace(reqLine), "player never fired a /bnsi request");

            // part 2: replay programmatically, exactly like AllohaTvCdnProvider.GetBnsiJsonAsync:
            // fresh page -> viewporti meta blob -> undo the sigma shuffle -> POST with the host's
            // borth prefix and the api key as the body token
            using var handler = new SocketsHttpHandler();
            using var httpClient = new HttpClient(handler);
            httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0");
            httpClient.DefaultRequestHeaders.Add("Origin", $"https://{TorsoHost}");
            httpClient.DefaultRequestHeaders.Referrer = new Uri("https://alloha.tv/");
            httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApBugAllBearer);

            var pageRequest = new HttpRequestMessage(HttpMethod.Get, playerUrl);
            pageRequest.Version = HttpVersion.Version20;
            pageRequest.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            var pageResponse = await httpClient.SendAsync(pageRequest);
            Assert.True(pageResponse.IsSuccessStatusCode, $"page fetch failed: {(int)pageResponse.StatusCode}");
            var html = await pageResponse.Content.ReadAsStringAsync();

            var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
            var meta = doc.QuerySelector("meta[name='viewporti']");
            Assert.NotNull(meta);
            var blob = meta!.GetAttribute("content");
            Assert.False(string.IsNullOrEmpty(blob), "no content attribute on the viewporti meta");
            Assert.Equal(88, blob.Length);

            var fileMatch = Regex.Match(html, "\"active\":\\{\\s*\"id\":\\s*(\\d+)");
            Assert.True(fileMatch.Success, "no file id in the player page");
            var fileId = fileMatch.Groups[1].Value;

            // undo the player's gE/gg/gz shuffle -> wire = X|ts|sig in base64url
            var wire = new StringBuilder(88);
            for (var i = 0; i < 88; i++) { wire.Append(blob[AllohaTvCdnProvider.Sigma[i]]); }
            var wireStr = wire.ToString();

            var innerB64 = wireStr.Replace('-', '+').Replace('_', '/');
            switch (innerB64.Length % 4) {
                case 2: innerB64 += "=="; break;
                case 3: innerB64 += "="; break;
            }
            var inner = Encoding.UTF8.GetString(Convert.FromBase64String(innerB64));
            var parts = inner.Split('|');
            Assert.Equal(3, parts.Length);
            Assert.True(long.TryParse(parts[1], out var ts), $"bad signed ts in {inner}");

            var now = ts + AllohaTvCdnProvider.TsOffset;
            var lid = Guid.NewGuid().ToString("N").Substring(0, 16);
            var refB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://alloha.tv/"));
            var body = $"token={apiKey}&av1=true&autoplay=0&_ref=s1.{now}.{lid}.{refB64}&lid={lid}&audio=&subtitle=";

            var bnsiRequest = new HttpRequestMessage(HttpMethod.Post, $"https://{TorsoHost}/bnsi/movies/{fileId}");
            bnsiRequest.Version = HttpVersion.Version20;
            bnsiRequest.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            bnsiRequest.Headers.Add("X-Requested-With", "XMLHttpRequest");
            bnsiRequest.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
            bnsiRequest.Content.Headers.Add("Borth", $"{TorsoPrefix}|{wireStr}");

            var resp = await httpClient.SendAsync(bnsiRequest);
            var text = await resp.Content.ReadAsStringAsync();

            Assert.True(resp.IsSuccessStatusCode, $"bnsi replay failed: {(int)resp.StatusCode} {text.Substring(0, Math.Min(150, text.Length))}");
            Assert.Contains("hlsSource", text);
        }
    }
}