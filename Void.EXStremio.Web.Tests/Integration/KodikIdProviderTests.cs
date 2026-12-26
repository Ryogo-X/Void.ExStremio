using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Kodik;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration test: the kodik search api resolves imdb -> kinopoisk ids - the kp-keyed
    // providers only fire once the aggregator has a kp id for the title.
    public class KodikIdProviderTests {
        static KodikIdProvider CreateProvider() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return new KodikIdProvider(
                services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>(),
                NullLogger<KodikIdProvider>.Instance);
        }

        [Fact]
        public async Task GetKinopoiskIdAsync_ByImdbId_ReturnsKpId() {
            var provider = CreateProvider();

            // frieren - kinopoisk id 5401195 (matches kinopoisk's own search suggest)
            Assert.Equal("kp5401195", await provider.GetKinopoiskIdAsync("tt22248376"));
        }

        [Fact]
        public async Task GetKinopoiskIdAsync_UnknownImdbId_ReturnsNull() {
            var provider = CreateProvider();

            Assert.Null(await provider.GetKinopoiskIdAsync("tt99999999"));
        }

        [Fact]
        public async Task GetKinopoiskIdAsync_NonImdbId_ReturnsNull() {
            var provider = CreateProvider();

            Assert.Null(await provider.GetKinopoiskIdAsync("kp5401195"));
        }
    }
}