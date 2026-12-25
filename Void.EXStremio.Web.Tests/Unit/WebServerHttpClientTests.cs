using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using Void.EXStremio.Web.Providers.Catalog;
using Void.EXStremio.Web.Providers.Media;

namespace Void.EXStremio.Web.Tests.Unit {
    // Regression: ConfigureHttpClientDefaults adds a browser User-Agent to every factory client.
    // A named client that sets its own User-Agent must not end up sending both, and a named
    // client's longer timeout must survive the 15s baseline. Drives the real WebServer setup.
    // GetValues("User-Agent") returns the UA split into product tokens, so the duplication check
    // rejoins them and compares against the single expected string.
    public class WebServerHttpClientTests {
        const string FirefoxUA = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";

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
        public void ProxyClient_SingleUserAgentAndAcceptLanguage_KeepsLongerTimeout() {
            var client = CreateFactory().CreateClient("proxy");

            // exactly one Firefox UA (baseline only, named config no longer re-adds it) and one
            // Accept-Language (ru-RU + ru;q=0.5, not duplicated); the 60s timeout must survive
            Assert.Equal(FirefoxUA, UserAgentOf(client));
            Assert.Equal(2, client.DefaultRequestHeaders.GetValues(HeaderNames.AcceptLanguage).Count());
            Assert.Equal(TimeSpan.FromSeconds(60), client.Timeout);
        }

        [Fact]
        public void VeoveoClient_KeepsLongerTimeout_SingleUserAgent() {
            var client = CreateFactory().CreateClient(nameof(VeoveoCdnProvider));

            Assert.Equal(FirefoxUA, UserAgentOf(client));
            Assert.Equal(TimeSpan.FromSeconds(45), client.Timeout);
        }
    }
}