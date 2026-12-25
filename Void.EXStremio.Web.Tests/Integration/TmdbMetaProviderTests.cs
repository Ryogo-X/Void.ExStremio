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
            // the key-less case is handled by RequiresEnvFact skipping the tests; the empty
            // key just keeps the provider constructible
            var apiKey = Environment.GetEnvironmentVariable(TmdbConfig.CONFIG_API_KEY);
            provider = new TmdbMetaProvider(httpClientFactory, new TmdbConfig(apiKey ?? string.Empty));
        }

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
        public void CanGetAdditionalMetadata_TmdbAndImdbIds() {
            Assert.True(provider.CanGetAdditionalMetadata("tmdb27205"));
            Assert.True(provider.CanGetAdditionalMetadata("tt1375666"));
            Assert.False(provider.CanGetAdditionalMetadata("kp447301"));
        }

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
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

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
        public async Task GetAdditionalMetadataAsync_MovieByTmdbId_ReturnsMeta() {
            var meta = await provider.GetAdditionalMetadataAsync("movie", "tmdb27205"); // Inception

            Assert.NotNull(meta);
            Assert.Equal("Inception", meta.Name);
            Assert.Equal("2010", meta.Year);
            Assert.Equal("tt1375666", meta.ImdbId);
        }

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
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

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
        public async Task GetAdditionalMetadataAsync_UnknownImdbId_ReturnsNull() {
            // TMDB /find answers with empty result lists for ids it has never seen
            var meta = await provider.GetAdditionalMetadataAsync("movie", "tt000000000");
            Assert.Null(meta);
        }

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
        public async Task GetAdditionalMetadataAsync_UnsupportedType_Throws() {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAdditionalMetadataAsync("channel", "tmdb27205"));
        }

        [RequiresEnvFact(TmdbConfig.CONFIG_API_KEY)]
        public async Task GetAdditionalMetadataAsync_NonMatchingId_Throws() {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAdditionalMetadataAsync("movie", "kp447301"));
        }
    }
}
