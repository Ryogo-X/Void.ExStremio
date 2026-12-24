using Microsoft.Extensions.DependencyInjection;
using Void.EXStremio.Web.Providers.Metadata;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live TMDB API (https://api.themoviedb.org).
    // Requires the TMDB_API_KEY environment variable (same one the app reads in Program.cs).
    public class TmdbMetaProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        readonly TmdbMetaProvider provider;

        public TmdbMetaProviderTests() {
            var apiKey = Environment.GetEnvironmentVariable(TmdbConfig.CONFIG_API_KEY);
            if (string.IsNullOrWhiteSpace(apiKey)) {
                throw new InvalidOperationException($"Environment variable {TmdbConfig.CONFIG_API_KEY} is not set - required to run TMDB integration tests.");
            }

            provider = new TmdbMetaProvider(httpClientFactory, new TmdbConfig(apiKey));
        }

        [Fact]
        public void CanGetAdditionalMetadata_TmdbAndImdbIds() {
            Assert.True(provider.CanGetAdditionalMetadata("tmdb27205"));
            Assert.True(provider.CanGetAdditionalMetadata("tt1375666"));
            Assert.False(provider.CanGetAdditionalMetadata("kp447301"));
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_MovieByImdbId_ReturnsMeta() {
            var meta = await provider.GetAdditionalMetadataAsync("movie", "tt1375666"); // Inception

            Assert.NotNull(meta);
            Assert.Equal("Inception", meta.Name);
            Assert.Equal("2010", meta.Year);
            Assert.Equal("movie", meta.Type);
            Assert.Equal("tt1375666", meta.ImdbId);
            Assert.Equal(27205, meta.TmdbId);
            Assert.NotEmpty(meta.AlternativeTitles);
            Assert.NotEmpty(meta.LocalizedTitles);
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_MovieByTmdbId_ReturnsMeta() {
            var meta = await provider.GetAdditionalMetadataAsync("movie", "tmdb27205"); // Inception

            Assert.NotNull(meta);
            Assert.Equal("Inception", meta.Name);
            Assert.Equal("2010", meta.Year);
            Assert.Equal("tt1375666", meta.ImdbId);
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_SeriesByImdbId_ReturnsMeta() {
            var meta = await provider.GetAdditionalMetadataAsync("series", "tt0944947"); // Game of Thrones

            Assert.NotNull(meta);
            Assert.Equal("Game of Thrones", meta.Name);
            Assert.Equal("2011", meta.Year);
            Assert.Equal("series", meta.Type);
            Assert.Equal(2011, meta.StartYear);
            Assert.Equal(2019, meta.EndYear);
            Assert.Equal("tt0944947", meta.ImdbId);
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_UnknownImdbId_ReturnsNull() {
            // TMDB /find answers with empty result lists for ids it has never seen
            var meta = await provider.GetAdditionalMetadataAsync("movie", "tt000000000");
            Assert.Null(meta);
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_UnsupportedType_Throws() {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAdditionalMetadataAsync("channel", "tmdb27205"));
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_NonMatchingId_Throws() {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAdditionalMetadataAsync("movie", "kp447301"));
        }
    }
}
