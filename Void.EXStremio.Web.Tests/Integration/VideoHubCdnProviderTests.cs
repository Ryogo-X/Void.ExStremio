using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.VideoHub;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live cdnvideohub player api (plapi.cdnvideohub.com, keyless).
    // Flow: playlist?pub&aggr&id (fresh short-lived vt) -> video/{vkId}?vt (needs a browser ua
    // + the lostfilm5.org origin) -> vk okcdn hls master. The master's variants are extension-
    // less root-relative paths bound to the fetching ip, so the streams go through
    // /stream/proxy; the tests assert the url shape, not liveness.
    public class VideoHubCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            // the vk cdn edge 400s the firefox baseline and plapi 403s non-browser uas
            // (same as the app's named client)
            services.AddHttpClient(nameof(VideoHubCdnProvider)).ConfigureHttpClient(httpClient => {
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            });
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        VideoHubCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new VideoHubCdnProvider(httpClientFactory, cache, NullLogger<VideoHubCdnProvider>.Instance);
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
        public async Task GetStreams_Movie_ByKpId_ReturnsProxiedMasterPerVoice() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp447301"); // Inception

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                var original = DecodeStreamUrl(s.Url);
                Assert.StartsWith("https://", original);
                // the vk okcdn master host rotates (ok6-14.vkuser.net, vdNNN.okcdn.ru, ...)
                Assert.Matches("(vkuser\\.net|okcdn\\.ru)", original);
                Assert.Contains("video.m3u8", original);
                Assert.Equal("VideoHub", s.ProviderName);
                Assert.Equal("videohub", s.CdnName);
            });
            // one stream per voice-over, each distinguishable by its translation
            Assert.Equal(streams.Length, streams.Select(s => s.Translation).Distinct().Count());
            Assert.All(streams, s => Assert.False(string.IsNullOrWhiteSpace(s.Translation)));
        }

        [Fact]
        public async Task GetStreams_Movie_ByImdbId_ReturnsProxiedMaster() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt1375666"); // Inception

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Matches("(vkuser\\.net|okcdn\\.ru)", DecodeStreamUrl(s.Url)));
        }

        [Fact]
        public async Task GetStreams_Series_Episode_ReturnsOneStreamPerVoice() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp6058297", season: 1, episode: 1); // Dexter: Resurrection S1E1

            Assert.NotEmpty(streams);
            // the catalog carries a dozen dubs for this episode
            Assert.True(streams.Length > 1, $"expected multiple voices, got {streams.Length}");
            Assert.All(streams, s => {
                Assert.Matches("(vkuser\\.net|okcdn\\.ru)", DecodeStreamUrl(s.Url));
                Assert.StartsWith("S1 E1", s.Title);
            });
        }

        [Fact]
        public async Task GetStreams_Series_WithoutEpisode_ReturnsFirstEpisode() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("kp6058297", season: 1);

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.StartsWith("S1 E1", s.Title));
        }

        [Fact]
        public async Task GetStreams_TitleNotInCatalog_ReturnsEmpty() {
            var provider = CreateProvider();
            // an id the catalog doesn't carry - it answers a vkId-less placeholder item,
            // which SelectItems filters out, leaving nothing to stream
            var streams = await provider.GetStreams("tt9999999");

            Assert.Empty(streams);
        }
    }
}