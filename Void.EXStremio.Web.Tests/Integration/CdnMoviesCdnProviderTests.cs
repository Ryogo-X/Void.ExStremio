using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.CdnMovies;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live CdnMovies balanser (api.cdnmovies.net + the
    // {tenant}.cdnmovies-stream.online player, token-keyed). Flow: v1/contents search ->
    // iframe?translation_id&token (requires the cdnmovies.net referer) -> '#2' file blob ->
    // trash-decoy base64 -> quality playlist "[240p]<url>.mp4:hls:...,…" -> proxied mp4s.
    // The cdn hosts rotate (satdb.online is nxdomain at the time of writing), so the tests
    // assert the url shape, not liveness.
    public class CdnMoviesCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        CdnMoviesCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new CdnMoviesCdnProvider(httpClientFactory, cache, NullLogger<CdnMoviesCdnProvider>.Instance);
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
        public async Task GetStreams_Movie_ByImdbId_ReturnsProxiedMp4AtHighestQuality() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt1375666"); // Inception

            // one translation - only the highest quality tier of its playlist is exposed
            Assert.Single(streams);
            var s = streams[0];
            var original = DecodeStreamUrl(s.Url);
            Assert.StartsWith("https://", original);
            Assert.EndsWith(".mp4", original);
            Assert.Equal("CdnMovies", s.ProviderName);
            Assert.Equal(1080, s.Quality);
        }

        [Fact]
        public async Task GetStreams_Movie_ByKpId_ReturnsProxiedMp4Ladder() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp447301"); // Inception

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.EndsWith(".mp4", DecodeStreamUrl(s.Url)));
        }

        [Fact]
        public async Task GetStreams_Series_Episode_ReturnsOneStreamAtHighestQuality() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt0944947", season: 1, episode: 1); // Game of Thrones S1E1

            // one translation - the highest quality across every file is the only stream
            Assert.Single(streams);
            var s = streams[0];
            var original = DecodeStreamUrl(s.Url);
            Assert.Contains("/tvseries/", original);
            Assert.EndsWith(".mp4", original);
            Assert.Equal(1080, s.Quality);
        }
    }
}