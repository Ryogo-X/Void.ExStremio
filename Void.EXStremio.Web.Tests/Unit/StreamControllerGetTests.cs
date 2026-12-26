using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Controllers;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    // StreamController.GetAsync parses the {sourceId} segment: strips a .json suffix, splits on
    // ':' and extracts season/episode when three numeric-ish parts are present. The parsed values
    // are observed through the media provider's GetStreams arguments.
    public class StreamControllerGetTests {
        class RecordingMediaProvider : IMediaProvider {
            public string? LastId;
            public int? LastSeason;
            public int? LastEpisode;

            public string ServiceName => "Stub";
            public bool CanGetStreams(string id) => true;
            public bool CanGetMedia(MediaLink link) => true;
            public Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
                LastId = id;
                LastSeason = season;
                LastEpisode = episode;
                return Task.FromResult(Array.Empty<MediaStream>());
            }
            public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
                return Task.FromResult<IMediaSource>(new StreamMediaSource("video/mp4", new MemoryStream(new byte[] { 1 }), 1));
            }
        }

        class StubFactory : IHttpClientFactory {
            public HttpClient CreateClient(string name) => new HttpClient();
        }

        static (StreamController controller, RecordingMediaProvider provider) CreateController() {
            var provider = new RecordingMediaProvider();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IMediaProvider>(provider);
            var serviceProvider = services.BuildServiceProvider();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var circuitBreaker = new ProviderCircuitBreaker();

            var controller = new StreamController(
                new StubFactory(),
                new IdResolver(serviceProvider, cache, circuitBreaker, NullLogger<IdResolver>.Instance),
                new MetaEnricher(serviceProvider, cache, circuitBreaker, NullLogger<MetaEnricher>.Instance),
                new StreamAggregator(serviceProvider, circuitBreaker, cache, NullLogger<StreamAggregator>.Instance),
                new PlaylistRewriter(new StubFactory(), serviceProvider),
                NullLogger<StreamController>.Instance);

            var context = new DefaultHttpContext();
            context.RequestServices = serviceProvider;
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            return (controller, provider);
        }

        [Fact]
        public async Task GetAsync_MovieId_NoSeasonEpisode() {
            var (controller, provider) = CreateController();

            await controller.GetAsync("movie", "tt0032138", CancellationToken.None);

            Assert.Equal("tt0032138", provider.LastId);
            Assert.Null(provider.LastSeason);
            Assert.Null(provider.LastEpisode);
        }

        [Fact]
        public async Task GetAsync_SeriesId_ParsesSeasonAndEpisode() {
            var (controller, provider) = CreateController();

            await controller.GetAsync("series", "tt0032138:1:5", CancellationToken.None);

            Assert.Equal("tt0032138", provider.LastId);
            Assert.Equal(1, provider.LastSeason);
            Assert.Equal(5, provider.LastEpisode);
        }

        [Fact]
        public async Task GetAsync_JsonSuffix_IsStripped() {
            var (controller, provider) = CreateController();

            await controller.GetAsync("movie", "tt0032138.json", CancellationToken.None);
            Assert.Equal("tt0032138", provider.LastId);
            Assert.Null(provider.LastSeason);

            await controller.GetAsync("series", "tt0032138:2:3.json", CancellationToken.None);
            Assert.Equal("tt0032138", provider.LastId);
            Assert.Equal(2, provider.LastSeason);
            Assert.Equal(3, provider.LastEpisode);
        }

        [Fact]
        public async Task GetAsync_NonNumericSeason_EpisodeIgnored() {
            var (controller, provider) = CreateController();

            await controller.GetAsync("series", "tt1:abc:def", CancellationToken.None);

            Assert.Equal("tt1", provider.LastId);
            Assert.Null(provider.LastSeason);
            Assert.Null(provider.LastEpisode);
        }

        [Fact]
        public async Task GetAsync_TwoParts_NoSeasonEpisode() {
            var (controller, provider) = CreateController();

            // only two parts (id: something) - the > 2 guard leaves season/episode null
            await controller.GetAsync("series", "tt1:abc", CancellationToken.None);

            Assert.Equal("tt1", provider.LastId);
            Assert.Null(provider.LastSeason);
            Assert.Null(provider.LastEpisode);
        }

        [Fact]
        public async Task GetAsync_NonImdbId_SkipsResolverAndEnricher() {
            var (controller, provider) = CreateController();

            // a kp id goes straight to the aggregator without the tt-prefix resolver/enricher path
            await controller.GetAsync("movie", "kp12345", CancellationToken.None);

            Assert.Equal("kp12345", provider.LastId);
            Assert.Null(provider.LastSeason);
        }
    }
}