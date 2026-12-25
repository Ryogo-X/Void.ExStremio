using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Cdp;
using Void.EXStremio.Web.Providers.Media;
using Void.EXStremio.Web.Providers.Media.AllohaTv;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // Regression: HttpResponseMessage must be disposed so its connection returns to the pool -
    // undisposed responses leak sockets under load. The factory-based call sites are asserted
    // here via a content that tracks disposal; the raw-hclient bnsi path is the same fix by review.
    public class HttpResponseDisposalTests {
        class TrackingStringContent : StringContent {
            public bool Disposed { get; private set; }
            public TrackingStringContent(string value, string mediaType) : base(value, Encoding.UTF8, mediaType) { }
            protected override void Dispose(bool disposing) {
                Disposed = true;
                base.Dispose(disposing);
            }
        }

        class StubHandler : HttpMessageHandler {
            readonly Func<HttpRequestMessage, HttpResponseMessage> responder;
            public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) { this.responder = responder; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                var response = responder(request);
                // IsPlaylistAsync dereferences RequestMessage.RequestUri when probing
                response.RequestMessage ??= request;
                return Task.FromResult(response);
            }
        }

        class StubFactory : IHttpClientFactory {
            readonly StubHandler handler;
            public StubFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) { this.handler = new StubHandler(responder); }
            public HttpClient CreateClient(string name) => new HttpClient(handler);
        }

        static HttpResponseMessage Ok(HttpContent content) => new HttpResponseMessage(HttpStatusCode.OK) { Content = content };

        [Fact]
        public async Task Veoveo_GetStreams_DisposesIframeAndEpisodesResponses() {
            var iframe = new TrackingStringContent("<html>window.MOVIE_ID=123;</html>", "text/html");
            var episodes = new TrackingStringContent("""
                [{"id":1,"title":"Фильм","order":0,"season":{"id":1,"order":0},"m3u8MasterFilePath":null,"episodeVariants":[
                  {"id":10,"episodeId":1,"duration":100,"filepath":"https://cdn.example.com/a.m3u8","title":"Оригинал","streamQuality":"WEB_DL"}
                ]}]
                """, "application/json");
            var factory = new StubFactory(request => Ok(request.RequestUri!.AbsolutePath.Contains("iframe") ? iframe : episodes));
            var provider = new VeoveoCdnProvider(factory, new MemoryCache(new MemoryCacheOptions()), NullLogger<VeoveoCdnProvider>.Instance);

            var streams = await provider.GetStreams("tt0000001");

            Assert.Single(streams);
            Assert.True(iframe.Disposed);
            Assert.True(episodes.Disposed);
        }

        [Fact]
        public async Task Alloha_GetKinopoiskIdAsync_DisposesResponse() {
            var content = new TrackingStringContent("""{"data":{"id_kp":447301}}""", "application/json");
            var factory = new StubFactory(_ => Ok(content));
            var provider = new AllohaTvCdnProvider(factory, new MemoryCache(new MemoryCacheOptions()), new AllohaTvConfig("key"), new SharedCdpBrowser(NullLogger<SharedCdpBrowser>.Instance), NullLogger<AllohaTvCdnProvider>.Instance);

            var kpId = await provider.GetKinopoiskIdAsync("tt1375666");

            Assert.Equal("kp447301", kpId);
            Assert.True(content.Disposed);
        }

        [Fact]
        public async Task PlaylistRewriter_IsPlaylistAsync_DisposesProbeResponse() {
            var content = new TrackingStringContent("#EXTM3U", "application/vnd.apple.mpegurl");
            var factory = new StubFactory(_ => Ok(content));
            var rewriter = new PlaylistRewriter(factory, new ServiceCollection().BuildServiceProvider());

            // unknown extension - the probe path is the one that leaked
            var isPlaylist = await rewriter.IsPlaylistAsync("http://cdn.example.com/play/unknown");

            Assert.True(isPlaylist);
            Assert.True(content.Disposed);
        }
    }
}