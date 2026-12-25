using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Void.EXStremio.Web.Controllers;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: the /stream/play url-decoding path with a stub media provider.
    public class StreamControllerPlayTests {
        class StubMediaProvider : IMediaProvider {
            public string ServiceName => "Stub";
            public bool CanGetStreams(string id) => false;
            public bool CanGetMedia(MediaLink link) => true;
            public Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
                return Task.FromResult(Array.Empty<MediaStream>());
            }
            public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
                return Task.FromResult<IMediaSource>(new StreamMediaSource("video/mp4", new MemoryStream(new byte[] { 1, 2, 3 }), 3));
            }
        }

        class StubFactory : IHttpClientFactory {
            public HttpClient CreateClient(string name) => new HttpClient();
        }

        static (StreamController controller, DefaultHttpContext context) CreateController() {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IMediaProvider, StubMediaProvider>();
            var serviceProvider = services.BuildServiceProvider();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var circuitBreaker = new ProviderCircuitBreaker();

            var controller = new StreamController(
                new StubFactory(),
                new IdResolver(serviceProvider, cache, circuitBreaker, serviceProvider.GetRequiredService<ILogger<IdResolver>>()),
                new MetaEnricher(serviceProvider, cache, circuitBreaker, serviceProvider.GetRequiredService<ILogger<MetaEnricher>>()),
                new StreamAggregator(serviceProvider, circuitBreaker, serviceProvider.GetRequiredService<ILogger<StreamAggregator>>()),
                new PlaylistRewriter(new StubFactory(), serviceProvider),
                serviceProvider.GetRequiredService<ILogger<StreamController>>());

            var context = new DefaultHttpContext();
            context.RequestServices = serviceProvider;
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            return (controller, context);
        }

        static string PlayUrl(string uri) {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(uri));
        }

        [Fact]
        public async Task Play_MalformedBase64_ReturnsBadRequest() {
            var (controller, _) = CreateController();

            var result = await controller.Play("not!base64!!!", "stub", MediaFormatType.HLS, "1080", CancellationToken.None);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(400, badRequest.StatusCode);
        }

        [Fact]
        public async Task Play_DecodesToGarbageUri_ReturnsBadRequest() {
            var (controller, _) = CreateController();

            var result = await controller.Play(PlayUrl("not a uri"), "stub", MediaFormatType.HLS, "1080", CancellationToken.None);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(400, badRequest.StatusCode);
        }

        [Fact]
        public async Task Play_ValidUrl_ReturnsFileStream() {
            var (controller, _) = CreateController();

            var result = await controller.Play(PlayUrl("https://cdn.example.com/movie.mp4"), "stub", MediaFormatType.HLS, "1080", CancellationToken.None);

            var file = Assert.IsType<FileStreamResult>(result);
            Assert.Equal("video/mp4", file.ContentType);
        }
    }
}