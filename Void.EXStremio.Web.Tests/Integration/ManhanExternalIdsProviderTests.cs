using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Ids;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration test: manhan's external-ids api maps titles between the imdb and
    // kinopoisk id spaces - the aggregator relies on it for kp-keyed providers.
    public class ManhanExternalIdsProviderTests {
        static ManhanExternalIdsProvider CreateProvider() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return new ManhanExternalIdsProvider(
                services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>(),
                NullLogger<ManhanExternalIdsProvider>.Instance);
        }

        [Fact]
        public async Task GetKinopoiskIdAsync_ByImdbId_ReturnsKpId() {
            var provider = CreateProvider();

            Assert.Equal("kp14379064", await provider.GetKinopoiskIdAsync("tt38973703"));
        }

        [Fact]
        public async Task GetKinopoiskIdAsync_UnknownImdbId_ReturnsNull() {
            var provider = CreateProvider();

            Assert.Null(await provider.GetKinopoiskIdAsync("tt99999999"));
        }

        [Fact]
        public async Task GetImdbIdFromKinopoiskIdAsync_ReturnsImdbId() {
            var provider = CreateProvider();

            Assert.Equal("tt38973703", await provider.GetImdbIdFromKinopoiskIdAsync("14379064"));
        }

        [Fact]
        public async Task GetImdbIdFromTmdbAsync_DoesNotThrow() {
            var provider = CreateProvider();

            // manhan's tmdb coverage is sparse - the call must simply miss, not fail
            await provider.GetImdbIdFromTmdbAsync("209867");
        }
    }
}