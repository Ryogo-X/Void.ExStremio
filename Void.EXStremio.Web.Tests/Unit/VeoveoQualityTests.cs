using System.Net;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: veoveo quality resolution from episodeVariants - the streamQuality rip tags
    // (WEB_DL, BDRIP, ...) mapped to typical heights, pixel numbers in variant titles winning,
    // and one stream per variant with a distinguishable title.
    public class VeoveoQualityTests {
        class StubHandler : HttpMessageHandler {
            readonly Func<HttpRequestMessage, HttpResponseMessage> responder;
            public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) { this.responder = responder; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                return Task.FromResult(responder(request));
            }
        }

        static VeoveoCdnProvider CreateProvider(string episodesJson) {
            IHttpClientFactory factory = new StubFactory(request => {
                if (request.RequestUri!.AbsolutePath.Contains("iframe")) {
                    return new HttpResponseMessage(HttpStatusCode.OK) {
                        Content = new StringContent("<html>window.MOVIE_ID=123;</html>", Encoding.UTF8, "text/html")
                    };
                }
                return new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(episodesJson, Encoding.UTF8, "application/json")
                };
            });
            return new VeoveoCdnProvider(factory, new MemoryCache(new MemoryCacheOptions()), NullLogger<VeoveoCdnProvider>.Instance);
        }

        class StubFactory : IHttpClientFactory {
            readonly StubHandler handler;
            public StubFactory(Func<HttpRequestMessage, HttpResponseMessage> responder) { this.handler = new StubHandler(responder); }
            public HttpClient CreateClient(string name) => new HttpClient(handler);
        }

        const string EpisodesJson = """
            [{"id":1,"title":"Эпизод 1","order":1,"season":{"id":1,"order":1},"m3u8MasterFilePath":null,"episodeVariants":[
              {"id":10,"episodeId":1,"duration":100,"filepath":"https://cdn.example.com/a.m3u8","title":"Оригинал","streamQuality":null},
              {"id":11,"episodeId":1,"duration":100,"filepath":"https://cdn.example.com/b.mp4","title":"Default","streamQuality":"WEB_DL"},
              {"id":12,"episodeId":1,"duration":100,"filepath":"https://cdn.example.com/c.mp4","title":"1080p","streamQuality":"HDTV"},
              {"id":13,"episodeId":1,"duration":100,"filepath":"https://cdn.example.com/d.mp4","title":null,"streamQuality":"SATRIP"}
            ]}]
            """;

        [Fact]
        public async Task GetStreams_MapsVariantQualityAndKeepsVariantsDistinct() {
            var provider = CreateProvider(EpisodesJson);

            var streams = await provider.GetStreams("tt0000001");

            // null tag + voice-over title -> unknown; WEB_DL -> 1080; title "1080p" beats the HDTV tag; SATRIP -> 576
            Assert.Equal([0, 1080, 1080, 576], streams.Select(s => s.Quality).ToArray());
            Assert.Equal(
                ["Эпизод 1 [Оригинал]", "Эпизод 1 [Default]", "Эпизод 1 [1080p]", "Эпизод 1"],
                streams.Select(s => s.Title!).ToArray());
            Assert.Equal("[VeoVeo]\n[1080p]", streams[1].Name);
            Assert.All(streams, s => Assert.Equal("veoveo", s.CdnName));
        }

        [Fact]
        public async Task GetStreams_MasterPlaylist_SingleUnknownQualityStream() {
            var episodesJson = """
                [{"id":1,"title":"Фильм","order":0,"season":{"id":1,"order":0},"m3u8MasterFilePath":"https://cdn.example.com/master.m3u8","episodeVariants":[
                  {"id":10,"episodeId":1,"duration":100,"filepath":"https://cdn.example.com/a.m3u8","title":"Оригинал","streamQuality":"WEB_DL"}
                ]}]
                """;
            var provider = CreateProvider(episodesJson);

            var streams = await provider.GetStreams("tt0000001");

            // a master playlist aggregates every quality - one stream, quality unknown
            var stream = Assert.Single(streams);
            Assert.Equal(0, stream.Quality);
            Assert.Equal("https://cdn.example.com/master.m3u8", DecodeStreamUrl(stream.Url));
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/proxy/";
            Assert.StartsWith(prefix, url);
            return Encoding.UTF8.GetString(Convert.FromBase64String(url!.Substring(prefix.Length)));
        }
    }
}