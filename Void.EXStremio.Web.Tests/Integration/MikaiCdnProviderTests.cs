using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Mikai;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live mikai api (keyless). The search indexes imdb ids exactly;
    // frieren s1 (tt22248376) carries 9 voice-over releases whose ashdi sources resolve to
    // inline hls masters (1080/720/480).
    public class MikaiCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient(nameof(MikaiCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            });
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        MikaiCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new MikaiCdnProvider(httpClientFactory, cache, NullLogger<MikaiCdnProvider>.Instance);
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/play/";
            Assert.StartsWith(prefix, url);
            var encoded = url!.Substring(prefix.Length);
            var question = encoded.IndexOf('?');
            if (question >= 0) { encoded = encoded.Substring(0, question); }
            return Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(encoded)));
        }

        [Fact]
        public void CanGetStreams_ImdbOnly() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt22248376"));
            // the catalog is anime-only and its search indexes imdb ids; kp ids arrive via the
            // aggregator's imdb resolution
            Assert.False(provider.CanGetStreams("kp5401195"));
        }

        [Fact]
        public async Task GetStreams_Anime_ReturnsAshdiMastersPerDub() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt22248376"); // frieren s1 - 9 voice-overs

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                var original = DecodeStreamUrl(s.Url);
                Assert.StartsWith("https://ashdi.vip/", original);
                Assert.Contains(".m3u8", original);
                Assert.Equal("Mikai", s.ProviderName);
                Assert.Equal("mikai", s.CdnName);
            });
            // the per-dub streams must survive the aggregator's cdn+name+title dedupe
            Assert.True(streams.Length > 1, $"expected multiple voice-overs, got {streams.Length}");
            Assert.Contains(streams, s => s.Quality >= 1080);
        }

        [Fact]
        public async Task GetStreams_Episode_ReturnsThatEpisode() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt22248376", season: 1, episode: 2);

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains(".m3u8", DecodeStreamUrl(s.Url)));
            // the inari dub names episodes s01eNN in its cdn path - at least one must carry it
            Assert.Contains(streams, s => DecodeStreamUrl(s.Url).Contains("s01e02", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task GetStreams_NonAnimeImdb_ReturnsEmpty() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt0133093"); // the matrix - not anime

            Assert.Empty(streams);
        }
    }
}