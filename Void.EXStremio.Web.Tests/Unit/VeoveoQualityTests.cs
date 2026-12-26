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

        [Fact]
        public void PostProcessPlaylist_CollapsesDuplicateAudioGroupsAndAddsLanguage() {
            var provider = CreateProvider("[]");
            var playlist = """
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio1080",NAME="01. Dubbing (RUS)",DEFAULT=YES,URI="http://h/a1.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio1080",NAME="10. Original (ENG)",DEFAULT=NO,URI="http://h/a10.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio720",NAME="01. Dubbing (RUS)",DEFAULT=YES,URI="http://h/b1.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio720",NAME="10. Original (ENG)",DEFAULT=NO,URI="http://h/b10.m3u8"
                #EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO="audio1080"
                v1080.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=2,AUDIO="audio720"
                v720.m3u8
                """;

            var result = provider.PostProcessPlaylist(playlist)!;
            var lines = result.Split('\n');

            // only the first group survives - one entry per track, not one per quality
            var audio = lines.Where(l => l.Contains("TYPE=AUDIO")).ToArray();
            Assert.Equal(2, audio.Length);
            Assert.All(audio, l => Assert.Contains("GROUP-ID=\"audio1080\"", l));
            // every variant points at the kept group
            Assert.Equal(2, lines.Count(l => l.Contains("AUDIO=\"audio1080\"")));
            Assert.DoesNotContain(lines, l => l.Contains("AUDIO=\"audio720\""));
            // language parsed from the (RUS)/(ENG) suffix
            Assert.Contains(audio, l => l.Contains("LANGUAGE=\"ru\""));
            Assert.Contains(audio, l => l.Contains("LANGUAGE=\"en\""));
        }

        [Fact]
        public void PostProcessPlaylist_CollapsesFailoverMirrorGroupsAndKeepsAllRenditions() {
            // lordfilm-style master: audio0 + failover-audio-0 mirror, rus0..rus3 distinct dubs + jpn5
            var provider = CreateProvider("[]");
            var playlist = """
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus0",DEFAULT=YES,LANGUAGE="ru",URI="http://h/a1.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus1",LANGUAGE="ru",URI="http://h/a2.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus2",LANGUAGE="ru",URI="http://h/a3.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="jpn5",LANGUAGE="ja",URI="http://h/a6.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="failover-audio-0",NAME="rus0",DEFAULT=YES,LANGUAGE="ru",URI="http://h/b1.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="failover-audio-0",NAME="jpn5",LANGUAGE="ja",URI="http://h/b6.m3u8"
                #EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=1280x720,AUDIO="audio0"
                v1.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=1280x720,AUDIO="failover-audio-0"
                v1b.m3u8
                """;

            var result = provider.PostProcessPlaylist(playlist)!;
            var lines = result.Split('\n');

            // the mirror group is gone, every russian rendition survives (distinct dubs),
            // one variant per resolution
            var audio = lines.Where(l => l.Contains("TYPE=AUDIO")).ToArray();
            Assert.Equal(4, audio.Length);
            Assert.Equal(3, audio.Count(l => l.Contains("LANGUAGE=\"ru\"")));
            Assert.Contains(audio, l => l.Contains("NAME=\"rus0\"") && l.Contains("LANGUAGE=\"ru\""));
            Assert.Contains(audio, l => l.Contains("NAME=\"jpn5\""));
            Assert.DoesNotContain(lines, l => l.Contains("failover-audio-0"));
            Assert.Single(lines, l => l.Contains("EXT-X-STREAM-INF"));
            Assert.Contains("v1.m3u8", lines);
        }

        [Fact]
        public void PostProcessPlaylist_SingleAudioGroup_LeftUntouched() {
            var provider = CreateProvider("[]");
            var playlist = """
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio",NAME="Only (RUS)",URI="http://h/a.m3u8"
                #EXT-X-STREAM-INF:BANDWIDTH=1,AUDIO="audio"
                v.m3u8
                """;

            Assert.Null(provider.PostProcessPlaylist(playlist));
        }
    }
}