using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Controllers;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: the /stream/play url-decoding path with a stub media provider.
    public class StreamControllerPlayTests {
        class StubMediaProvider : IMediaProvider {
            readonly Func<IMediaSource> mediaFactory;

            public StubMediaProvider(Func<IMediaSource> mediaFactory) {
                this.mediaFactory = mediaFactory;
            }

            public string ServiceName => "Stub";
            public bool CanGetStreams(string id) => false;
            public bool CanGetMedia(MediaLink link) => true;
            public Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
                return Task.FromResult(Array.Empty<MediaStream>());
            }
            public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
                return Task.FromResult(mediaFactory());
            }
        }

        class StubFactory : IHttpClientFactory {
            public HttpClient CreateClient(string name) => new HttpClient();
        }

        static (StreamController controller, DefaultHttpContext context) CreateController(Func<IMediaSource>? mediaFactory = null) {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IMediaProvider>(new StubMediaProvider(mediaFactory ?? (() => new StreamMediaSource("video/mp4", new MemoryStream(new byte[] { 1, 2, 3 }), 3))));
            var serviceProvider = services.BuildServiceProvider();
            var cache = new MemoryCache(new MemoryCacheOptions());
            var circuitBreaker = new ProviderCircuitBreaker();

            var controller = new StreamController(
                new StubFactory(),
                new IdResolver(serviceProvider, cache, circuitBreaker, serviceProvider.GetRequiredService<ILogger<IdResolver>>()),
                new MetaEnricher(serviceProvider, cache, circuitBreaker, serviceProvider.GetRequiredService<ILogger<MetaEnricher>>()),
                new StreamAggregator(serviceProvider, circuitBreaker, cache, serviceProvider.GetRequiredService<ILogger<StreamAggregator>>()),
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

        [Fact]
        public async Task Play_KnownContentLength_SetsContentLengthHeader() {
            var (controller, context) = CreateController();

            await controller.Play(PlayUrl("https://cdn.example.com/movie.mp4"), "stub", MediaFormatType.HLS, "1080", CancellationToken.None);

            Assert.Equal("3", context.Response.Headers["Content-Length"].ToString());
        }

        [Fact]
        public async Task Play_UnknownContentLength_OmitsContentLengthHeader() {
            var (controller, context) = CreateController(() => new StreamMediaSource("video/mp4", new MemoryStream(new byte[] { 1, 2, 3 }), null));

            await controller.Play(PlayUrl("https://cdn.example.com/movie.mp4"), "stub", MediaFormatType.HLS, "1080", CancellationToken.None);

            // a chunked upstream response must not be announced as a 0-byte body
            Assert.False(context.Response.Headers.ContainsKey("Content-Length"));
        }

        [Fact]
        public async Task Play_RangeRequest_SeekableSlice_ServesSliceWithoutMvcReslicing() {
            // the provider fetched bytes 100-104 of a 1000-byte file upstream and hands back that
            // exact 5-byte slice; MVC range processing would re-apply "bytes=100-104" against the
            // 5-byte stream and answer 416 with an empty body
            var slice = new byte[] { 10, 11, 12, 13, 14 };
            var (controller, context) = CreateController(() => new StreamMediaSource("video/mp4", new MemoryStream(slice), 5) {
                AcceptRanges = "bytes",
                ContentRange = "bytes 100-104/1000"
            });
            context.Request.Headers.Range = "bytes=100-104";
            var responseBody = new MemoryStream();
            context.Response.Body = responseBody;

            var result = await controller.Play(PlayUrl("https://cdn.example.com/movie.mp4"), "stub", MediaFormatType.HLS, "1080", CancellationToken.None);

            var file = Assert.IsType<FileStreamResult>(result);
            Assert.False(file.EnableRangeProcessing);

            // run the real executor so the range re-slicing behavior is what's under test
            await new FileStreamResultExecutor(NullLoggerFactory.Instance).ExecuteAsync(
                new ActionContext { HttpContext = context }, file);

            Assert.Equal(206, context.Response.StatusCode);
            Assert.Equal("bytes 100-104/1000", context.Response.Headers["Content-Range"].ToString());
            Assert.Equal("bytes", context.Response.Headers["Accept-Ranges"].ToString());
            Assert.Equal("5", context.Response.Headers["Content-Length"].ToString());
            Assert.Equal(slice, responseBody.ToArray());
        }
    }
}