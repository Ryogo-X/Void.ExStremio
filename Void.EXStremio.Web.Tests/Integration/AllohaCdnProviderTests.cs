using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Alloha;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: mint a real alloha session through the headless-edge player page
    // (api.alloha.tv catalog -> token_movie -> /bnsi hls ladder) and assert the emitted
    // stream urls. The mint costs a browser page load per test, so keep the cases lean.
    public class AllohaCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient(nameof(AllohaCdnProvider));
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        AllohaCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new AllohaCdnProvider(httpClientFactory, cache, NullLogger<AllohaCdnProvider>.Instance);
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/play/";
            Assert.StartsWith(prefix, url);
            var encoded = url!.Substring(prefix.Length);
            var question = encoded.IndexOf('?');
            if (question >= 0) { encoded = encoded.Substring(0, question); }
            return Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt1375666"));
            Assert.True(provider.CanGetStreams("kp301"));
            Assert.False(provider.CanGetStreams("301"));
        }

        [Fact]
        public async Task GetStreams_Movie_ByKpId_ReturnsUserplayMasters() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp301"); // Матрица - 17 voice-overs, up to 2160p

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                var original = DecodeStreamUrl(s.Url);
                Assert.StartsWith("https://", original);
                Assert.Contains("userplay.live", original);
                Assert.Equal("Alloha", s.ProviderName);
                Assert.Equal("alloha", s.CdnName);
                Assert.True(s.Quality > 0, $"expected a quality, got {s.Quality}");
            });
            // the per-track streams must survive the aggregator's cdn+name+title dedupe
            Assert.True(streams.Length > 1, $"expected multiple voice-overs, got {streams.Length}");
        }

        [Fact]
        public async Task GetStreams_Movie_ByImdbId_ReturnsUserplayMasters() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt1375666"); // Inception

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains("userplay.live", DecodeStreamUrl(s.Url)));
        }

        [Fact]
        public async Task GetStreams_TitleNotInCatalog_ReturnsEmpty() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt9999999");

            Assert.Empty(streams);
        }
    }
}