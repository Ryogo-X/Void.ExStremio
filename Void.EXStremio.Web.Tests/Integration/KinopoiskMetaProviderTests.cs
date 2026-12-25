using Microsoft.Extensions.DependencyInjection;
using Void.EXStremio.Web.Providers.Catalog;
using Void.EXStremio.Web.Providers.Metadata;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live Kinopoisk GraphQL API (https://graphql.kinopoisk.ru).
    public class KinopoiskMetaProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            // mirror the named "kinopoisk" client registration in Program.cs
            var services = new ServiceCollection();
            services.AddHttpClient(KinopoiskCatalogProvider.HTTP_CLIENT_KEY, httpClient => {
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Kinopoisk/1.0.0");
                httpClient.DefaultRequestHeaders.Add("Service-Id", "76");
            }).ConfigurePrimaryHttpMessageHandler(config => new HttpClientHandler {
                ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            });
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        readonly KinopoiskMetaProvider provider = new KinopoiskMetaProvider(httpClientFactory);

        [Fact]
        public void CanGetAdditionalMetadata_OnlyKinopoiskIds() {
            Assert.True(provider.CanGetAdditionalMetadata("kp447301"));
            Assert.False(provider.CanGetAdditionalMetadata("tt1375666"));
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_Movie_ReturnsMeta() {
            var meta = await provider.GetAdditionalMetadataAsync("movie", "kp447301"); // Inception

            Assert.NotNull(meta);
            Assert.Equal("Inception", meta.Name);
            Assert.Equal("2010", meta.Year);
            Assert.Equal("447301", meta.KpId);
            Assert.NotEmpty(meta.LocalizedTitles);
            Assert.False(string.IsNullOrWhiteSpace(meta.Description));
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_Series_ReturnsMeta() {
            var meta = await provider.GetAdditionalMetadataAsync("series", "kp464963"); // Game of Thrones

            Assert.NotNull(meta);
            Assert.Equal("Game of Thrones", meta.Name);
            Assert.Equal("2011", meta.Year);
            Assert.Equal("464963", meta.KpId);
            Assert.NotEmpty(meta.LocalizedTitles);
            Assert.False(string.IsNullOrWhiteSpace(meta.Description));
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_UnknownId_ReturnsNull() {
            // kinopoisk returns null movie data for unknown ids; the provider returns null instead of dereferencing it
            var meta = await provider.GetAdditionalMetadataAsync("movie", "kp999999999");

            Assert.Null(meta);
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_NonKinopoiskId_Throws() {
            await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetAdditionalMetadataAsync("movie", "tt1375666"));
        }
    }
}
