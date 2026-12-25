using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Kodik;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live kodik api (kodik-api.com, public token) and the
    // player chain end to end: /search -> embed page -> player script -> /ftor ->
    // caesar+base64-decoded solodcdn manifests. The cdn serves without a referer, so
    // the streams are /stream/proxy-wrapped like lordfilm's.
    public class KodikCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        KodikCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new KodikCdnProvider(httpClientFactory, cache, NullLogger<KodikCdnProvider>.Instance);
        }

        static string DecodeProxiedUrl(string url) {
            Assert.StartsWith("/stream/proxy/", url);
            return Encoding.UTF8.GetString(Convert.FromBase64String(url["/stream/proxy/".Length..]));
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt0409591"));
            Assert.True(provider.CanGetStreams("kp283290"));
            Assert.False(provider.CanGetStreams("9542"));
        }

        [Fact]
        public async Task GetStreams_Series_ByImdbId_ReturnsDubbedManifests() {
            var provider = CreateProvider();
            // Naruto - 220 episodes, several voice dubs (2x2, AniDUB, AniRise, OPRUS)
            var streams = await provider.GetStreams("tt0409591", season: 1, episode: 1);

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                Assert.Equal("Kodik", s.ProviderName);
                Assert.Equal("kodik", s.CdnName);
                Assert.True(s.Quality is 240 or 360 or 480 or 720, $"unexpected quality: {s.Quality}");
                Assert.False(string.IsNullOrWhiteSpace(s.Translation));

                var original = DecodeProxiedUrl(s.Url!);
                Assert.Contains("solodcdn.com", original);
                Assert.Contains(".m3u8", original);
            });
        }

        [Fact]
        public async Task GetStreams_Movie_ByImdbId_ReturnsManifests() {
            var provider = CreateProvider();
            // Spirited Away - a movie embed (kodikplayer.com/video/...)
            var streams = await provider.GetStreams("tt0245429");

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains("solodcdn.com", DecodeProxiedUrl(s.Url!)));
        }

        [Fact]
        public async Task GetStreams_UnknownId_ReturnsEmpty() {
            var provider = CreateProvider();

            var streams = await provider.GetStreams("tt99999999");

            Assert.Empty(streams);
        }
    }
}