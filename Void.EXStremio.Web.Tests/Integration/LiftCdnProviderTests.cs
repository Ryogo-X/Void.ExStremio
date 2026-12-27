using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Lift;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live zenithjs embed api (keyless). The embed carries a
    // seasons array (serials) or a source block (movies); streams resolve to *.interkh.com
    // hls masters whose segments bind to the fetching ip, so the urls go through
    // /stream/proxy; the tests assert the url shape, not liveness.
    public class LiftCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            // zenithjs serves chrome uas only (verified 2026-12), same as the app's named client
            services.AddHttpClient(nameof(LiftCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            });
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        LiftCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new LiftCdnProvider(httpClientFactory, cache, NullLogger<LiftCdnProvider>.Instance);
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/proxy/";
            Assert.StartsWith(prefix, url);
            return Encoding.UTF8.GetString(Convert.FromBase64String(url!.Substring(prefix.Length)));
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt13560574"));
            Assert.True(provider.CanGetStreams("kp5401195"));
            Assert.False(provider.CanGetStreams("5401195"));
        }

        [Fact]
        public async Task GetStreams_Series_Episode_ReturnsProxiedInterkhMaster() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp5401195", season: 1, episode: 1); // Frieren S1E1

            Assert.NotEmpty(streams);
            // dash flag is off - only the hls master is emitted
            Assert.Contains(streams, s => DecodeStreamUrl(s.Url).Contains("master.m3u8"));
            Assert.DoesNotContain(streams, s => DecodeStreamUrl(s.Url).Contains(".mpd"));
            Assert.All(streams, s => {
                var original = DecodeStreamUrl(s.Url);
                Assert.StartsWith("https://", original);
                Assert.Contains("interkh.com", original);
                Assert.Equal("Lift", s.ProviderName);
                Assert.Equal("lift", s.CdnName);
                Assert.Equal("S1 E1", s.Title);
            });
            Assert.True(streams[0].Quality > 0, $"expected a probed quality, got {streams[0].Quality}");
        }

        [Fact]
        public async Task GetStreams_DashFlagOn_EmitsMpdWith1080Quality() {
            LiftCdnProvider.EnableDashStreams = true;
            try {
                var provider = CreateProvider();
                var streams = await provider.GetStreams("kp5401195", season: 1, episode: 1);

                Assert.Contains(streams, s => DecodeStreamUrl(s.Url).Contains("master.m3u8"));
                Assert.Contains(streams, s => DecodeStreamUrl(s.Url).Contains(".mpd"));
                Assert.Contains(streams, s => s.Quality == 1080);
            } finally {
                LiftCdnProvider.EnableDashStreams = false;
            }
        }

        [Fact]
        public async Task GetStreams_Series_WithoutSeason_ReturnsFirstSeasonFirstEpisode() {
            var provider = CreateProvider();
            // the live embed lists season 2 before season 1 - the provider must still pick s1
            var streams = await provider.GetStreams("kp5401195");

            Assert.NotEmpty(streams);
            Assert.Equal("S1 E1", streams[0].Title);
        }

        [Fact]
        public async Task GetStreams_Movie_ByKpId_ReturnsProxiedMaster() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp301"); // Матрица

            Assert.NotEmpty(streams);
            Assert.Contains(streams, s => DecodeStreamUrl(s.Url).Contains("master.m3u8"));
            Assert.All(streams, s => Assert.False(string.IsNullOrWhiteSpace(s.Translation)));
        }

        [Fact]
        public async Task GetStreams_Series_MissingSeason_ReturnsEmpty() {
            var provider = CreateProvider();
            // friersen carries seasons 1-2 only - a requested season 5 must yield nothing
            // (videohub semantics: no fallback to another season, which would mislabel)
            var streams = await provider.GetStreams("kp5401195", season: 5);

            Assert.Empty(streams);
        }

        [Fact]
        public async Task GetStreams_TitleNotInCatalog_ReturnsEmpty() {
            var provider = CreateProvider();
            // the live api answers 404 with an error page for unknown ids
            var streams = await provider.GetStreams("tt9999999");

            Assert.Empty(streams);
        }
    }
}
