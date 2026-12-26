using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.LordFilm;
using Void.EXStremio.Web.Providers.Media.LordFilm.Models;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests for the lordfilm parsers - offline, against fixture html shaped like the
    // live datavex/nextembed embed answers and the DLE /search-result/ page.
    public class LordFilmParserTests {
        [Theory]
        [InlineData(727, 38)]
        [InlineData(682, 942)]
        [InlineData(645, 1078)]
        public void GetJhash_MatchesSiteScript(long code, int expected) {
            // values verified against the live site's get_jhash script
            Assert.Equal(expected, LordFilmSession.GetJhash(code));
        }

        [Fact]
        public void FixedEncode_MatchesFixedEncodeURIComponent() {
            var encoded = LordFilmSession.FixedEncode("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
            Assert.Contains("%28Windows%20NT%2010.0%3B", encoded);
            Assert.Contains("x64%29", encoded);
        }

        [Fact]
        public void ParseSearch_ExtractsItems() {
            var html = """
                <div class="shortcontent"><div class="th-item">
                <a class="th-in" href="https://rg.lordfilm5.pro/filmy/30747-nachalo-2010.html"><img src="/poster.jpg"></a>
                <div class="th-title">Начало</div>
                <div class="th-series">2010</div>
                </div><div class="th-item">
                <a class="th-in" href="https://rg.lordfilm5.pro/serialy/52300-nachalo-2022.html"><img src="/poster2.jpg"></a>
                <div class="th-title">Начало: 1 сезон</div>
                <div class="th-series">2022</div>
                </div></div>
                """;

            var items = LordFilmCdnProvider.ParseSearch(html);

            Assert.Equal(2, items.Length);
            Assert.Equal("https://rg.lordfilm5.pro/filmy/30747-nachalo-2010.html", items[0].Uri);
            Assert.Equal("Начало", items[0].Name);
            Assert.Equal("2010", items[0].Year);
            Assert.Equal("Начало: 1 сезон", items[1].Name);
        }

        [Fact]
        public async Task ParseEmbedAsync_Movie_SourceBlock() {
            var html = """
                <script>
                var playerData = {
                    source: {
                        dash: "https://edge.interkh.com/10_26/a.mpd?fckz2=x",
                        dasha: "https://edge.interkh.com/10_26/b.mpd?fckz2=x",
                        hls: "https://edge.interkh.com/10_17/master.m3u8?fckz2=x&hu=y",
                        audio: {"names":["Рус. Дублированный","Eng.Original"],"order":[0,1]},
                        cc: [{"url":"https://edge.interkh.com/subs/en.vtt","name":"Eng. full - 1"}]
                    }
                };
                </script>
                """;

            var embed = await LordFilmCdnProvider.ParseEmbedAsync(html);

            Assert.NotNull(embed);
            Assert.Null(embed.Seasons);
            Assert.NotNull(embed.Movie);
            Assert.Equal("https://edge.interkh.com/10_17/master.m3u8?fckz2=x&hu=y", embed.Movie.Hls);
            Assert.Equal("https://edge.interkh.com/10_26/b.mpd?fckz2=x", embed.Movie.Dash);
            Assert.Equal(["Рус. Дублированный", "Eng.Original"], embed.Movie.AudioNames!);
            Assert.Single(embed.Movie.Cc!);
            Assert.Equal("https://edge.interkh.com/subs/en.vtt", embed.Movie.Cc![0].Url);
        }

        [Fact]
        public async Task ParseEmbedAsync_Serial_SeasonsBlock() {
            var html = """
                <script>
                var playerData = {
                    playlist: {
                        open: true,
                        id: 64220,
                        current: { season: 1, episode: "1" },
                        seasons: [
                            {"season":1,"blocked":false,"episodes":[
                                {"episode":"2","hls":"https://edge.interkh.com/e2/master.m3u8","dasha":"https://edge.interkh.com/e2.mpd","audio":{"names":["Рус. Дублированный"]},"cc":[],"title":"Начало (1 сезон) - 2 серия"},
                                {"episode":"1","hls":"https://edge.interkh.com/e1/master.m3u8","dasha":"https://edge.interkh.com/e1.mpd","audio":{"names":["Рус. Дублированный"]},"cc":[],"title":"Начало (1 сезон) - 1 серия"}
                            ]},
                            {"season":2,"blocked":false,"episodes":[
                                {"episode":"1","hls":"https://edge.interkh.com/s2e1/master.m3u8","title":"Начало (2 сезон) - 1 серия"}
                            ]}
                        ]
                    }
                };
                </script>
                """;

            var embed = await LordFilmCdnProvider.ParseEmbedAsync(html);

            Assert.NotNull(embed);
            Assert.Null(embed.Movie);
            Assert.NotNull(embed.Seasons);
            Assert.Equal(2, embed.Seasons.Length);
            Assert.Equal(1, embed.Seasons[0].Season);
            // episodes are sorted by number even when the api lists them out of order
            Assert.Equal("1", embed.Seasons[0].Episodes[0].Episode);
            Assert.Equal("https://edge.interkh.com/e1/master.m3u8", embed.Seasons[0].Episodes[0].Hls);
            Assert.Equal("Начало (1 сезон) - 1 серия", embed.Seasons[0].Episodes[0].Title);
            Assert.Equal(2, embed.Seasons[1].Season);
        }

        [Fact]
        public async Task ParseEmbedAsync_NoSources_ReturnsNull() {
            var html = "<html><body>К сожалению, видео недоступно</body></html>";

            var embed = await LordFilmCdnProvider.ParseEmbedAsync(html);

            Assert.Null(embed);
        }

        [Fact]
        public void PostProcessPlaylist_KeepsAllSameLanguageRenditions() {
            // lordfilm master: audio0 + failover-audio-0 mirror, rus0..rus4 distinct dubs + jpn5
            var services = new ServiceCollection();
            services.AddHttpClient();
            var provider = new LordFilmCdnProvider(
                services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>(),
                new MemoryCache(new MemoryCacheOptions()),
                NullLogger<LordFilmCdnProvider>.Instance);
            var playlist = """
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus0",DEFAULT=YES,LANGUAGE="ru",URI="http://h/a1.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus1",DEFAULT=NO,LANGUAGE="ru",URI="http://h/a2.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus2",DEFAULT=NO,LANGUAGE="ru",URI="http://h/a3.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus3",DEFAULT=NO,LANGUAGE="ru",URI="http://h/a4.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="rus4",DEFAULT=NO,LANGUAGE="ru",URI="http://h/a5.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="jpn5",DEFAULT=NO,LANGUAGE="ja",URI="http://h/a6.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="failover-audio-0",NAME="rus0",DEFAULT=YES,LANGUAGE="ru",URI="http://h/b1.m3u8"
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="failover-audio-0",NAME="jpn5",DEFAULT=NO,LANGUAGE="ja",URI="http://h/b6.m3u8"
                #EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=1280x720,AUDIO="audio0"
                v1.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=1,RESOLUTION=1280x720,AUDIO="failover-audio-0"
                v1b.m3u8
                """;

            var result = provider.PostProcessPlaylist(playlist)!;
            var lines = result.Split('\n');

            // the mirror group is gone, but every russian rendition survives - they are
            // distinct dubs, not re-encodes of one voice-over
            var audio = lines.Where(l => l.Contains("TYPE=AUDIO")).ToArray();
            Assert.Equal(6, audio.Length);
            Assert.All(audio, l => Assert.Contains("GROUP-ID=\"audio0\"", l));
            Assert.Equal(5, audio.Count(l => l.Contains("LANGUAGE=\"ru\"")));
            Assert.Single(audio, l => l.Contains("NAME=\"jpn5\""));
            Assert.DoesNotContain(lines, l => l.Contains("failover-audio-0"));
            // one variant per resolution
            Assert.Single(lines, l => l.Contains("EXT-X-STREAM-INF"));
            Assert.Contains("v1.m3u8", lines);
        }
    }
}