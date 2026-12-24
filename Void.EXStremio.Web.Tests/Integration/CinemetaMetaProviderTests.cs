using Microsoft.Extensions.DependencyInjection;
using Void.EXStremio.Web.Providers.Metadata;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live Cinemeta API (https://v3-cinemeta.strem.io).
    public class CinemetaMetaProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        readonly CinemetaMetaProvider provider = new CinemetaMetaProvider(httpClientFactory);

        [Fact]
        public async Task GetMetadataAsync_Movie_ReturnsMeta() {
            var meta = await provider.GetMetadataAsync("movie", "tt1375666"); // Inception

            Assert.NotNull(meta);
            Assert.Equal("Inception", meta.Name);
            Assert.Equal("movie", meta.Type);
            Assert.Equal("tt1375666", meta.ImdbId);
            Assert.Equal(2010, meta.GetYear());
            Assert.NotNull(meta.Poster);
            Assert.False(string.IsNullOrWhiteSpace(meta.Description));
        }

        [Fact]
        public async Task GetMetadataAsync_Series_ReturnsMeta() {
            // regression: Cinemeta returns popularities.stremio_lib as a decimal for series
            var meta = await provider.GetMetadataAsync("series", "tt0944947"); // Game of Thrones

            Assert.NotNull(meta);
            Assert.Equal("Game of Thrones", meta.Name);
            Assert.Equal("series", meta.Type);
            Assert.Equal("tt0944947", meta.ImdbId);
            Assert.Equal(2011, meta.GetYear());
        }

        [Fact]
        public async Task GetMetadataAsync_UnknownId_Throws() {
            // Cinemeta answers 404 for ids it has never seen; GetFromJsonAsync surfaces it as HttpRequestException
            await Assert.ThrowsAsync<HttpRequestException>(() => provider.GetMetadataAsync("movie", "tt000000000"));
        }
    }
}
