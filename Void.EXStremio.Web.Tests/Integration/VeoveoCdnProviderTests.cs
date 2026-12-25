using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live VeoVeo balanser (api.rstprgapipt.com, keyless).
    // Flow: iframe?imdb/kp (requires Referer https://veoveo.io/) -> window.MOVIE_ID content-id
    // -> catalog-api/episodes -> episodeVariants[].filepath (direct HLS via content-router).
    public class VeoveoCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        VeoveoCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new VeoveoCdnProvider(httpClientFactory, cache, NullLogger<VeoveoCdnProvider>.Instance);
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/proxy/";
            Assert.StartsWith(prefix, url);
            return Encoding.UTF8.GetString(Convert.FromBase64String(url!.Substring(prefix.Length)));
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt1375666"));
            Assert.True(provider.CanGetStreams("kp447301"));
            Assert.False(provider.CanGetStreams("447301"));
        }

        [Fact]
        public async Task GetStreams_Movie_ByImdbId_ReturnsProxiedHls() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt1375666"); // Inception

            Assert.Single(streams);
            var original = DecodeStreamUrl(streams[0].Url);
            Assert.StartsWith("https://api.rstprgapipt.com/content-router/", original);
            Assert.Contains(".m3u8", original);
            Assert.Equal("VeoVeo", streams[0].ProviderName);
        }

        [Fact]
        public async Task GetStreams_Movie_ByKpId_ReturnsProxiedHls() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp447301"); // Inception

            Assert.Single(streams);
            var original = DecodeStreamUrl(streams[0].Url);
            Assert.StartsWith("https://api.rstprgapipt.com/content-router/", original);
            Assert.Contains(".m3u8", original);
        }

        [Fact]
        public async Task GetStreams_Series_Episode_ReturnsProxiedHls() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp404900", season: 1, episode: 1); // Breaking Bad S1E1

            Assert.Single(streams);
            var original = DecodeStreamUrl(streams[0].Url);
            Assert.StartsWith("https://api.rstprgapipt.com/content-router/", original);
            Assert.Contains(".m3u8", original);
        }
    }
}