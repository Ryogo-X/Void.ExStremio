using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Void.EXStremio.Web.Controllers;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: stubs the upstream cdn so the proxy path can be exercised without network access.
    public class StreamControllerProxyTests {
        // minimal IHttpClientFactory backed by a canned responder
        class StubFactory : IHttpClientFactory {
            readonly HttpMessageHandler handler;
            public StubFactory(HttpMessageHandler handler) { this.handler = handler; }
            public HttpClient CreateClient(string name) => new HttpClient(handler);
        }

        class StubHandler : HttpMessageHandler {
            readonly Func<HttpRequestMessage, HttpResponseMessage> responder;
            public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) { this.responder = responder; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                var response = responder(request);
                // PlaylistRewriter.IsPlaylistAsync dereferences RequestMessage.RequestUri when probing
                response.RequestMessage = request;
                return Task.FromResult(response);
            }
        }

        static (StreamController controller, DefaultHttpContext context) CreateController(HttpMessageHandler handler) {
            var services = new ServiceCollection();
            services.AddLogging();
            var serviceProvider = services.BuildServiceProvider();
            var httpClientFactory = new StubFactory(handler);
            var cache = new MemoryCache(new MemoryCacheOptions());
            var circuitBreaker = new ProviderCircuitBreaker();

            var controller = new StreamController(
                httpClientFactory,
                new IdResolver(serviceProvider, cache, circuitBreaker, serviceProvider.GetRequiredService<ILogger<IdResolver>>()),
                new MetaEnricher(serviceProvider, cache, circuitBreaker, serviceProvider.GetRequiredService<ILogger<MetaEnricher>>()),
                new StreamAggregator(serviceProvider, circuitBreaker, cache, serviceProvider.GetRequiredService<ILogger<StreamAggregator>>()),
                new PlaylistRewriter(httpClientFactory, serviceProvider),
                serviceProvider.GetRequiredService<ILogger<StreamController>>());

            var context = new DefaultHttpContext();
            // UrlBuilder.AbsoluteUrl needs a scheme/host to absolutize rewritten playlist uris
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost:5000");
            controller.ControllerContext = new ControllerContext { HttpContext = context };
            return (controller, context);
        }

        static string ProxyUrl(string uri) {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(uri));
        }

        [Fact]
        public async Task Proxy_UpstreamNotFound_ForwardsStatusAndBody() {
            var (controller, context) = CreateController(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound) {
                Content = new StringContent("<html>not found</html>", Encoding.UTF8, "text/html")
            }));

            var result = await controller.Proxy(ProxyUrl("https://cdn.example.com/movie.mp4"), CancellationToken.None);

            // the upstream 404 must not be masked as 200
            Assert.Equal(404, context.Response.StatusCode);
            var file = Assert.IsType<FileStreamResult>(result);
            Assert.Equal("text/html", file.ContentType);
        }

        [Fact]
        public async Task Proxy_UpstreamWithoutContentType_FallsBackToOctetStream() {
            var (controller, context) = CreateController(new StubHandler(_ => {
                var response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Content = new StreamContent(new MemoryStream(new byte[] { 1, 2, 3 }));
                response.Content.Headers.ContentType = null;
                return response;
            }));

            var result = await controller.Proxy(ProxyUrl("https://cdn.example.com/segment.mp4"), CancellationToken.None);

            // no NRE on a missing content type
            var file = Assert.IsType<FileStreamResult>(result);
            Assert.Equal("application/octet-stream", file.ContentType);
            Assert.Equal(200, context.Response.StatusCode);
        }

        [Fact]
        public async Task Proxy_PlaylistUpstreamOk_RewritesAndForwards200() {
            var playlist = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\nhttp://cdn.example.com/1080p/index.m3u8\n";
            var (controller, context) = CreateController(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) {
                Content = new StringContent(playlist, Encoding.UTF8, "application/vnd.apple.mpegurl")
            }));

            // .m3u8 extension - IsPlaylistAsync detects it without probing, so the stub is hit once
            var result = await controller.Proxy(ProxyUrl("https://cdn.example.com/master.m3u8"), CancellationToken.None);

            var file = Assert.IsType<FileContentResult>(result);
            Assert.Equal(200, context.Response.StatusCode);
            Assert.Contains(ProxyUrl("http://cdn.example.com/1080p/index.m3u8"), Encoding.UTF8.GetString(file.FileContents));
        }

        [Fact]
        public async Task Proxy_PlaylistUpstreamNotFound_ForwardsStatusAndUnrewrittenBody() {
            var (controller, context) = CreateController(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound) {
                Content = new StringContent("<html>playlist gone</html>", Encoding.UTF8, "text/html")
            }));

            var result = await controller.Proxy(ProxyUrl("https://cdn.example.com/master.m3u8"), CancellationToken.None);

            // the upstream 404 must not be masked as 200, and the error page must not be proxified
            var file = Assert.IsType<FileContentResult>(result);
            Assert.Equal(404, context.Response.StatusCode);
            Assert.Equal("text/html", file.ContentType);
            Assert.Equal("<html>playlist gone</html>", Encoding.UTF8.GetString(file.FileContents));
        }

        [Fact]
        public void ParseRangeHeader_SuffixRange_ParsedAsOpenEndedStart() {
            var context = new DefaultHttpContext();
            context.Request.Headers["Range"] = "bytes=-500";

            var range = StreamController.ParseRangeHeader(context.Request);

            Assert.NotNull(range);
            var item = Assert.Single(range.Ranges);
            Assert.Null(item.From);
            Assert.Equal(500L, item.To);
        }

        [Theory]
        [InlineData("bytes=0-499", 0L, 499L)]
        [InlineData("bytes=500-", 500L, null)]
        public void ParseRangeHeader_NormalRanges(string header, long? from, long? to) {
            var context = new DefaultHttpContext();
            context.Request.Headers["Range"] = header;

            var range = StreamController.ParseRangeHeader(context.Request);

            Assert.NotNull(range);
            var item = Assert.Single(range.Ranges);
            Assert.Equal(from, item.From);
            Assert.Equal(to, item.To);
        }

        [Fact]
        public void ParseRangeHeader_Garbage_ReturnsNull() {
            var context = new DefaultHttpContext();
            context.Request.Headers["Range"] = "bytes=abc-";

            Assert.Null(StreamController.ParseRangeHeader(context.Request));
        }

        [Fact]
        public async Task Proxy_MalformedBase64_ReturnsBadRequest() {
            var (controller, _) = CreateController(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

            var result = await controller.Proxy("not!base64!!!", CancellationToken.None);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(400, badRequest.StatusCode);
        }

        [Fact]
        public async Task Proxy_DecodesToGarbageUri_ReturnsBadRequest() {
            var (controller, _) = CreateController(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)));

            var result = await controller.Proxy(Convert.ToBase64String(Encoding.UTF8.GetBytes("not a uri")), CancellationToken.None);

            var badRequest = Assert.IsType<BadRequestObjectResult>(result);
            Assert.Equal(400, badRequest.StatusCode);
        }
    }
}