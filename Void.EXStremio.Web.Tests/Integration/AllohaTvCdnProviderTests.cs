using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Cdp;
using Void.EXStremio.Web.Providers.Media.AllohaTv;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live Alloha backend (api.alloha.tv / apbugall.org / torso-as + aport-as
    // players / userplay.live edge). Exercises the fully-programmatic Borth path end to end - no browser.
    // Requires the ALLOHA_API_KEY environment variable (api.alloha.tv token).
    public class AllohaTvCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        AllohaTvCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            var key = Environment.GetEnvironmentVariable("ALLOHA_API_KEY");
            if (string.IsNullOrWhiteSpace(key)) {
                throw new InvalidOperationException("Environment variable ALLOHA_API_KEY is not set - required to run Alloha integration tests.");
            }
            return new AllohaTvCdnProvider(httpClientFactory, cache, new AllohaTvConfig(key), new SharedCdpBrowser(NullLogger<SharedCdpBrowser>.Instance), NullLogger<AllohaTvCdnProvider>.Instance);
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task GetKinopoiskIdAsync_Inception_ReturnsKpId() {
            var provider = CreateProvider();
            var kpId = await provider.GetKinopoiskIdAsync("tt1375666"); // Inception

            Assert.Equal("kp447301", kpId);
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public void CanGetStreams_OnlyKpPrefixed() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("kp447301"));
            Assert.False(provider.CanGetStreams("tt1375666"));
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task GetStreams_Movie_ReturnsQualitiesWithBlobUrls() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp447301"); // Inception

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                Assert.True(s.Quality > 0, $"stream missing quality: {s.Name}");
                Assert.Equal("allohatv", s.CdnName);
                Assert.False(string.IsNullOrWhiteSpace(s.Url));
                // the proxied url must decode to an absolute https edge blob
                var original = s.GetOriginalUrl();
                Assert.StartsWith("https://", original);
                Assert.Contains("/1/", original); // edge blob path shape
            });
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task GetStreams_Series_ReturnsQualities() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp404900", season: 5, episode: 1); // Breaking Bad S5E1

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                Assert.True(s.Quality > 0);
                Assert.Equal("allohatv", s.CdnName);
                Assert.StartsWith("https://", s.GetOriginalUrl());
            });
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task GetStreams_Series_UnknownEpisode_ReturnsEmpty() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp404900", season: 99, episode: 1);

            Assert.Empty(streams);
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task GetMedia_MovieMaster_ReturnsHlsPlaylist() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp447301");
            Assert.NotEmpty(streams);

            // rebuild the MediaLink the way /stream/play does, then fetch the master playlist
            var stream = streams[0];
            var playUri = new Uri("http://localhost" + stream.Url);
            var quality = System.Web.HttpUtility.ParseQueryString(playUri.Query)["quality"];
            var link = new MediaLink(new Uri(stream.GetOriginalUrl()!), "AllohaTv", MediaFormatType.HLS, quality!, MediaProxyType.Proxy);

            Assert.True(provider.CanGetMedia(link));
            var media = await provider.GetMedia(link);
            var playlist = Assert.IsType<PlaylistMediaSource>(media);
            var text = System.Text.Encoding.UTF8.GetString(playlist.Content);

            Assert.StartsWith("#EXTM3U", text);
            Assert.Contains("#EXT-X-STREAM-INF", text); // master with variant playlists
        }

        [RequiresEnvFact("ALLOHA_API_KEY")]
        public async Task GetMedia_SeriesVariant_ReturnsHlsPlaylist() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp404900", season: 5, episode: 1);
            Assert.NotEmpty(streams);

            var stream = streams[0];
            var playUri = new Uri("http://localhost" + stream.Url);
            var quality = System.Web.HttpUtility.ParseQueryString(playUri.Query)["quality"];
            var link = new MediaLink(new Uri(stream.GetOriginalUrl()!), "AllohaTv", MediaFormatType.HLS, quality!, MediaProxyType.Proxy);

            var media = await provider.GetMedia(link);
            var playlist = Assert.IsType<PlaylistMediaSource>(media);
            var text = System.Text.Encoding.UTF8.GetString(playlist.Content);

            Assert.StartsWith("#EXTM3U", text);
        }
    }
}