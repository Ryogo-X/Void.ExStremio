using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.LordFilm;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live lordfilm site (gw.lordfilm5.pro, keyless, behind the
    // get_jhash js challenge). Flow: title search on /search-result/ -> post page ->
    // datavex embed -> interkh hls master. The site has no imdb/kp ids, so the tests feed
    // the meta the way the StreamController does.
    public class LordFilmCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient(nameof(LordFilmCdnProvider)).ConfigureHttpClient(httpClient => {
                // the site's challenge only accepts chrome uas (same as the app's named client)
                httpClient.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.All
            });
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        LordFilmCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new LordFilmCdnProvider(httpClientFactory, cache, NullLogger<LordFilmCdnProvider>.Instance);
        }

        static ExtendedMeta Meta(string name, int year) {
            return new ExtendedMeta { Name = name, Year = year.ToString() };
        }

        static string DecodeProxyUrl(string url) {
            Assert.StartsWith("/stream/proxy/", url);
            return Encoding.UTF8.GetString(Convert.FromBase64String(url["/stream/proxy/".Length..]));
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt1375666"));
            Assert.True(provider.CanGetStreams("kp447301"));
            Assert.False(provider.CanGetStreams("9542"));
        }

        [Fact]
        public async Task GetStreams_NoMeta_ReturnsEmpty() {
            var provider = CreateProvider();

            var streams = await provider.GetStreams("tt1375666");

            Assert.Empty(streams);
        }

        [Fact]
        public async Task GetStreams_Movie_ReturnsProxiedHlsMaster() {
            var provider = CreateProvider();
            // Inception - the russian title lordfilm indexes it under
            var streams = await provider.GetStreams("tt1375666", meta: Meta("Начало", 2010));

            Assert.NotEmpty(streams);
            var stream = Assert.Single(streams);
            Assert.Equal("lordfilm", stream.CdnName);
            Assert.Equal("LordFilm", stream.ProviderName);
            Assert.Equal("Начало", stream.Title);

            var master = DecodeProxyUrl(stream.Url!);
            Assert.Contains("interkh.com", master);
            Assert.EndsWith(".m3u8", master.Split('?')[0]);
            // the hls master is multi-quality - the probe reads its top resolution
            Assert.True(stream.Quality is > 0 and <= 2160, $"unexpected quality: {stream.Quality}");
        }

        [Fact]
        public async Task GetStreams_Serial_ReturnsEpisodeMaster() {
            var provider = CreateProvider();
            // Breaking Bad
            var streams = await provider.GetStreams("tt0903747", season: 1, episode: 1, meta: Meta("Во все тяжкие", 2008));

            Assert.NotEmpty(streams);
            var stream = Assert.Single(streams);
            Assert.Equal("lordfilm", stream.CdnName);

            var master = DecodeProxyUrl(stream.Url!);
            Assert.Contains("interkh.com", master);
            Assert.EndsWith(".m3u8", master.Split('?')[0]);
        }

        [Fact]
        public async Task GetStreams_UnknownEpisode_ReturnsEmpty() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt0903747", season: 1, episode: 999, meta: Meta("Во все тяжкие", 2008));

            Assert.Empty(streams);
        }
    }
}