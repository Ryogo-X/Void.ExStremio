using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    public class PlaylistRewriterTests {
        // minimal IHttpClientFactory backed by a canned response
        class StubFactory : IHttpClientFactory {
            readonly HttpMessageHandler handler;
            public StubFactory(HttpMessageHandler handler) { this.handler = handler; }
            public HttpClient CreateClient(string name) => new HttpClient(handler);
        }

        class StubHandler : HttpMessageHandler {
            readonly string content;
            readonly string? contentType;
            readonly HttpStatusCode statusCode;
            public StubHandler(string content, string? contentType, HttpStatusCode statusCode = HttpStatusCode.OK) {
                this.content = content;
                this.contentType = contentType;
                this.statusCode = statusCode;
            }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                var response = new HttpResponseMessage(statusCode) {
                    Content = new StringContent(content, Encoding.UTF8, contentType ?? "text/plain"),
                    // IsPlaylistAsync reads the resolved uri off the response's request message
                    RequestMessage = request
                };
                // a null contentType simulates a response with no Content-Type header at all
                if (contentType == null) { response.Content.Headers.ContentType = null; }
                return Task.FromResult(response);
            }
        }

        static PlaylistRewriter CreateRewriter(string playlist, string? contentType = "application/vnd.apple.mpegurl", HttpStatusCode statusCode = HttpStatusCode.OK) {
            var services = new ServiceCollection();
            return new PlaylistRewriter(new StubFactory(new StubHandler(playlist, contentType, statusCode)), services.BuildServiceProvider());
        }

        static HttpRequest CreateRequest() {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "http";
            context.Request.Host = new HostString("localhost:5000");
            return context.Request;
        }

        static string ProxyFor(string cdnUri) {
            return "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(cdnUri));
        }

        [Theory]
        [InlineData("http://cdn.example.com/master.m3u8", true)]
        [InlineData("http://cdn.example.com/segment.ts", false)]
        [InlineData("http://cdn.example.com/init.m4s", false)]
        public async Task IsPlaylistAsync_KnownExtension_DetectedWithoutProbing(string uri, bool expected) {
            var rewriter = CreateRewriter("");
            Assert.Equal(expected, await rewriter.IsPlaylistAsync(uri));
        }

        [Fact]
        public async Task IsPlaylistAsync_Mpd_ShortCircuitsTrue() {
            // .mpd short-circuits before the content-type probe, so no http call happens
            var rewriter = CreateRewriter("");
            Assert.True(await rewriter.IsPlaylistAsync("https://ghzbfjzbazc.interkh.com/08_25/20/16/MLFF5JF6/1194536.mpd"));
        }

        [Fact]
        public async Task IsPlaylistAsync_MpdWithQuery_ShortCircuitsTrue() {
            // interkh signs the mpd with query params - the extension check must look at the
            // path, not the raw uri suffix, or the generic regex pass mangles the xml
            var rewriter = CreateRewriter("");
            Assert.True(await rewriter.IsPlaylistAsync("https://hye1eaipby4w.interkh.com/08_25/20/16/MLFF5JF6/1194536.mpd?fckz2=78bb80c9b42cfad&ha=e27ffa9a902e4a3"));
        }

        [Fact]
        public async Task FetchRewritten_RewritesAbsoluteAndRelativeUris() {
            var playlist = "#EXTM3U\n" +
                           "#EXT-X-STREAM-INF:BANDWIDTH=1000,RESOLUTION=1280x720\n" +
                           "720p/index.m3u8\n" +
                           "#EXT-X-STREAM-INF:BANDWIDTH=2000,RESOLUTION=1920x1080\n" +
                           "http://cdn.example.com/1080p/index.m3u8\n";
            var rewriter = CreateRewriter(playlist);

            var (content, contentType, statusCode) = await rewriter.FetchRewrittenAsync(CreateRequest(), "http://cdn.example.com/play/master.m3u8");
            var result = Encoding.UTF8.GetString(content);

            Assert.Equal(200, statusCode);

            // relative uri resolved against the playlist uri, then proxied
            Assert.Contains(ProxyFor("http://cdn.example.com/play/720p/index.m3u8"), result);
            // absolute uri proxied as-is
            Assert.Contains(ProxyFor("http://cdn.example.com/1080p/index.m3u8"), result);
            Assert.Equal("application/vnd.apple.mpegurl", contentType);
        }

        [Theory]
        [InlineData("application/x-mpegURL", true)]
        [InlineData("application/x-mpegurl", true)]
        [InlineData("application/vnd.apple.mpegurl", true)]
        [InlineData("text/plain", false)]
        public async Task IsPlaylistAsync_UnknownExtension_DetectsMpegurlCaseInsensitively(string contentType, bool expected) {
            // vk okcdn masters answer "application/x-mpegURL" - the detection must not be
            // case-sensitive, or the master would be served raw and its relative variants broken
            var rewriter = CreateRewriter("", contentType);
            Assert.Equal(expected, await rewriter.IsPlaylistAsync("https://cdn.example.com/video.m3u8?cmd=videoPlayerCdn"));
        }

        [Fact]
        public async Task FetchRewritten_RewritesExtensionlessRootRelativeVariants() {
            // vk okcdn masters carry variants like /expires/.../video/ - no extension for the
            // first regex alternative to latch onto
            var playlist = "#EXTM3U\n" +
                           "#EXT-X-STREAM-INF:BANDWIDTH=1000,RESOLUTION=1280x720\n" +
                           "/expires/123/srcIp/1.2.3.4/type/2/sig/abc/video/\n";
            var rewriter = CreateRewriter(playlist);

            var (content, _, _) = await rewriter.FetchRewrittenAsync(CreateRequest(), "https://cdn.example.com/video.m3u8?cmd=x");
            var result = Encoding.UTF8.GetString(content);

            Assert.Contains(ProxyFor("https://cdn.example.com/expires/123/srcIp/1.2.3.4/type/2/sig/abc/video/"), result);
        }

        [Fact]
        public async Task FetchRewritten_PreservesVndAppleMpegurlContentType() {
            var rewriter = CreateRewriter("#EXTM3U\nhttp://cdn.example.com/a.m3u8\n", "application/vnd.apple.mpegurl");

            var (_, contentType, _) = await rewriter.FetchRewrittenAsync(CreateRequest(), "http://cdn.example.com/master.m3u8");

            Assert.Equal("application/vnd.apple.mpegurl", contentType);
        }

        [Fact]
        public async Task FetchRewritten_FallsBackToMpegurl_WhenContentTypeMissing() {
            var rewriter = CreateRewriter("#EXTM3U\nhttp://cdn.example.com/a.m3u8\n", null);

            var (_, contentType, _) = await rewriter.FetchRewrittenAsync(CreateRequest(), "http://cdn.example.com/master.m3u8");

            Assert.Equal("application/vnd.apple.mpegurl", contentType);
        }

        [Fact]
        public async Task FetchRewritten_HyphenatedXMpegurl_FallsBackToVndApple() {
            // the content-type check looks for the literal ".mpegurl", which the hyphenated
            // alias "application/x-mpegurl" doesn't contain - so it falls back to the vnd form
            var rewriter = CreateRewriter("#EXTM3U\nhttp://cdn.example.com/a.m3u8\n", "application/x-mpegurl");

            var (_, contentType, _) = await rewriter.FetchRewrittenAsync(CreateRequest(), "http://cdn.example.com/master.m3u8");

            Assert.Equal("application/vnd.apple.mpegurl", contentType);
        }

        [Fact]
        public async Task FetchRewritten_UpstreamError_PassesBodyAndStatusThroughUnrewritten() {
            // a 404 error page must not be regex-rewritten into a fake playlist
            var errorBody = "<html><body>404 not found: http://cdn.example.com/gone.m3u8</body></html>";
            var rewriter = CreateRewriter(errorBody, "text/html", HttpStatusCode.NotFound);

            var (content, contentType, statusCode) = await rewriter.FetchRewrittenAsync(CreateRequest(), "http://cdn.example.com/play/master.m3u8");

            Assert.Equal(404, statusCode);
            // error pages keep their own content type instead of the mpegurl coercion
            Assert.Equal("text/html", contentType);
            Assert.Equal(errorBody, Encoding.UTF8.GetString(content));
        }

        // mpd-aware rewrite: interkh dash mpds carry relative SegmentTemplate templates
        // resolved against the first <BaseURL> mirror; the generic uri regex can't catch them
        const string MpdFixture = """
            <?xml version="1.0" encoding="UTF-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static">
              <BaseURL>https://ghzbfjzbazc.interkh.com/08_25/20/16/MLFF5JF6/</BaseURL>
              <Period id="0">
                <AdaptationSet maxHeight="1080" contentType="video">
                  <Representation mimeType="video/webm" bandwidth="6980440" height="1080" width="1920" id="6">
                    <SegmentTemplate initialization="21.1194536/init.webm?fckz2=x&amp;ha=y" media="21.1194536/$Number$.webm?hi=z&amp;hc=w" startNumber="1" timescale="1000000">
                      <SegmentTimeline><S t="0" d="10000000"></S></SegmentTimeline>
                    </SegmentTemplate>
                  </Representation>
                </AdaptationSet>
              </Period>
            </MPD>
            """;

        [Fact]
        public void RewriteMpd_ProxiesSegmentTemplatesAgainstBaseUrl() {
            var result = PlaylistRewriter.RewriteMpd(MpdFixture);

            Assert.NotNull(result);
            // the media template resolves against the first BaseURL; the $Number$ placeholder
            // stays literal inside the base64 and travels via ?seg= for the proxy to substitute
            Assert.Contains(ProxyFor("https://ghzbfjzbazc.interkh.com/08_25/20/16/MLFF5JF6/21.1194536/$Number$.webm?hi=z&hc=w") + "?seg=$Number$", result!);
            Assert.Contains(ProxyFor("https://ghzbfjzbazc.interkh.com/08_25/20/16/MLFF5JF6/21.1194536/init.webm?fckz2=x&ha=y"), result!);
            // the BaseURL itself is left alone - templates are absolute after the rewrite
            Assert.Contains("<BaseURL>https://ghzbfjzbazc.interkh.com/08_25/20/16/MLFF5JF6/</BaseURL>", result!);
        }
    }
}