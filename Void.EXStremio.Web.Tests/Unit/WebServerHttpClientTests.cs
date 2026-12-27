using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Void.EXStremio.Web.Providers.Catalog;
using Void.EXStremio.Web.Providers.Media;
using Void.EXStremio.Web.Providers.Media.Lift;
using Void.EXStremio.Web.Providers.Media.VideoHub;

namespace Void.EXStremio.Web.Tests.Unit {
    // Regression: ConfigureHttpClientDefaults adds a browser User-Agent to every factory client.
    // A named client that sets its own User-Agent must not end up sending both, and a named
    // client's longer timeout must survive the 15s baseline. Drives the real WebServer setup.
    // GetValues("User-Agent") returns the UA split into product tokens, so the duplication check
    // rejoins them and compares against the single expected string.
    public class WebServerHttpClientTests {
        const string FirefoxUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";
        const string ChromeUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        static IHttpClientFactory CreateFactory() {
            var services = new ServiceCollection();
            services.AddLogging();
            WebServer.ConfigureHttpClients(services);
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        static string UserAgentOf(HttpClient client) =>
            string.Join(" ", client.DefaultRequestHeaders.GetValues(HeaderNames.UserAgent));

        [Fact]
        public void KinopoiskClient_SingleUserAgentHeader() {
            var client = CreateFactory().CreateClient(KinopoiskCatalogProvider.HTTP_CLIENT_KEY);

            // the baseline Firefox UA must be replaced, not appended to
            Assert.Equal("Kinopoisk/1.0.0", UserAgentOf(client));
            Assert.Equal("76", client.DefaultRequestHeaders.GetValues("Service-Id").Single());
        }

        [Fact]
        public void ProxyClient_SingleChromeUserAgentAndAcceptLanguage_KeepsLongerTimeout() {
            var client = CreateFactory().CreateClient("proxy");

            // interkh (lordfilm's cdn) answers 410 to the firefox baseline, so the proxy client
            // replaces it with a chrome ua - exactly one, and one Accept-Language (not duplicated);
            // the 60s timeout must survive
            Assert.Equal(ChromeUA, UserAgentOf(client));
            Assert.Equal(2, client.DefaultRequestHeaders.GetValues(HeaderNames.AcceptLanguage).Count());
            Assert.Equal(TimeSpan.FromSeconds(60), client.Timeout);
        }

        [Fact]
        public void VeoveoClient_KeepsLongerTimeout_SingleUserAgent() {
            var client = CreateFactory().CreateClient(nameof(VeoveoCdnProvider));

            Assert.Equal(FirefoxUA, UserAgentOf(client));
            Assert.Equal(TimeSpan.FromSeconds(45), client.Timeout);
        }

        [Fact]
        public void VideoHubClient_SingleChromeUserAgent() {
            var client = CreateFactory().CreateClient(nameof(VideoHubCdnProvider));

            // vk okcdn 400s the firefox baseline and plapi 403s non-browser uas
            Assert.Equal(ChromeUA, UserAgentOf(client));
        }

        [Fact]
        public void LiftClient_SingleChromeUserAgent() {
            var client = CreateFactory().CreateClient(nameof(LiftCdnProvider));

            // zenithjs serves chrome uas only (verified 2026-12)
            Assert.Equal(ChromeUA, UserAgentOf(client));
        }
    }
}