using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Kinogo;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live kinogo.luxury dle search + cinemar.cc embed api (keyless,
    // no token gating). The #2 payload decode is exercised end-to-end; streams resolve to
    // host.cinemap.cc hls masters (240->1080 ladder) served without referer/ua gating.
    public class KinogoCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient(nameof(KinogoCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                httpClient.DefaultRequestVersion = new Version(1, 1);
                httpClient.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            });
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        KinogoCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new KinogoCdnProvider(httpClientFactory, cache, NullLogger<KinogoCdnProvider>.Instance);
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/proxy/";
            Assert.StartsWith(prefix, url);
            return Encoding.UTF8.GetString(Convert.FromBase64String(url!.Substring(prefix.Length)));
        }

        [Fact]
        public void CanGetStreams_KpOnly() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("kp301"));
            // the dle search indexes kp ids only - imdb ids arrive via the aggregator's kp resolution
            Assert.False(provider.CanGetStreams("tt0133093"));
        }

        [Fact]
        public async Task GetStreams_Movie_ReturnsCinemapMastersWithDubTitles() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp301"); // Матрица - up to 20 voice-overs

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                var original = DecodeStreamUrl(s.Url);
                Assert.StartsWith("https://", original);
                Assert.Contains("cinemap.cc", original);
                Assert.Equal("Kinogo", s.ProviderName);
                Assert.Equal("kinogo", s.CdnName);
            });
            // the per-dub streams must survive the aggregator's cdn+name+title dedupe
            Assert.True(streams.Length > 1, $"expected multiple voice-overs, got {streams.Length}");
            Assert.Contains(streams, s => s.Quality >= 1080);
        }

        [Fact]
        public async Task GetStreams_Movie_CarriesSubtitles() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp301");

            var withSubs = streams.Where(s => s.Subtitles != null && s.Subtitles.Length > 0).ToArray();
            Assert.NotEmpty(withSubs);
            Assert.All(withSubs[0].Subtitles!, sub => {
                Assert.StartsWith("/stream/proxy/", sub.Url);
                Assert.Contains(sub.Lang, new[] { "ru", "uk", "en" });
            });
        }

        [Fact]
        public async Task GetStreams_TitleNotIndexed_ReturnsEmpty() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp99999999");

            Assert.Empty(streams);
        }
    }
}