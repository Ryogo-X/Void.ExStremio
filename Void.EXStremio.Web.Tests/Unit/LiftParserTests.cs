using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Lift;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests for the lift parser - offline, against fixtures shaped like the live
    // zenithjs embed answers: serials carry a quoted-key "seasons:" json array (season 2
    // listed first, as the live friersen embed does), movies carry an unquoted-key
    // "source: {...}" block inside makePlayer({...}).
    public class LiftParserTests {
        static LiftCdnProvider CreateProvider() {
            var services = new ServiceCollection();
            services.AddHttpClient(nameof(LiftCdnProvider));
            var factory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
            return new LiftCdnProvider(factory, new MemoryCache(new MemoryCacheOptions()), NullLogger<LiftCdnProvider>.Instance);
        }

        static int CountOf(string text, string needle) {
            var count = 0;
            var pos = 0;
            while ((pos = text.IndexOf(needle, pos, StringComparison.Ordinal)) >= 0) { count++; pos += needle.Length; }
            return count;
        }
        const string SerialFixture = """
            seasons: [{"season":2,"blocked":false,"episodes":[{"episode":"1","id":820973,"videoKey":1228271,"dash":"https://hye1eaipby4w.interkh.com/01_26/24/16/ES4XIPJO/1228271.mpd?fckz2=x","hls":"https://hye1eaipby4w.interkh.com/01_24_26/01/24/16/IIV2N4BO/ZBGT3JUC.mp4/master.m3u8?fckz2=x","audio":{"names":["Anilibria","Japan Original"],"order":[0,1]},"cc":[{"url":"https://hye1eaipby4w.interkh.com/01_24_26/01/24/16/PGI5DWNJ/YTU5WM7O/4e5f9eef64.vtt?ha=x","name":"Eng. full gen. - 1"}]},{"episode":"2","id":820974,"hls":"https://hye1eaipby4w.interkh.com/01_24_26/01/24/16/KJ3BSAY3/56KMDYJX.mp4/master.m3u8?fckz2=x","audio":{"names":["Anilibria"],"order":[0]}}]},{"season":1,"blocked":false,"episodes":[{"episode":"1","id":820900,"hls":"https://hye1eaipby4w.interkh.com/08_20_25/08/20/16/QNFZ6WXH/REINK5KJ.mp4/master.m3u8?fckz2=x","audio":{"names":["Anilibria","delete"]},"cc":[]},{"episode":"2","id":820901,"hls":"https://hye1eaipby4w.interkh.com/08_20_25/08/20/16/3M2YO2O4/PUWHEVKT.mp4/master.m3u8?fckz2=x"}]}]
            """;

        const string MovieFixture = """
            <script data-name="mk">
            makePlayer({
                blocked: false ,
                title: "Матрица",
                source: {
                    dash: "https://hye1eaipby4w.interkh.com/07_26/28/02/MEPSV2JK/1267297.mpd?fckz2=0a983022d22dbc0",
                    dasha: "https://hye1eaipby4w.interkh.com/07_26/28/02/DVVYEBD2/1267297.mpd?fckz2=0a983022d22dbc0",
                    hls: "https://hye1eaipby4w.interkh.com/07_28_26/07/28/02/FT5T432M/DMK26PCI.mp4/master.m3u8?fckz2=0a983022d22dbc0&hu=e6b36975279d2da",
                    audio: {"names":["Рус. Дублированный","Eng.Original"],"order":[0,1]},
                    cc: [{"url":"https://hye1eaipby4w.interkh.com/07_28_26/07/28/02/4CZVHDKJ/I5FV7HMM/6426cdddaa.vtt?ha=x","name":"Рус. полные gen. - 1"},{"url":"https://hye1eaipby4w.interkh.com/07_28_26/07/28/02/4CZVHDKJ/I5FV7HMM/15ce3dd8d1.vtt?ha=x","name":"Eng. full - 2"}]
                },
                sections: []
            });
            </script>
            """;

        [Fact]
        public async Task ParseEmbedAsync_Serial_SortsSeasonsAndParsesEpisodes() {
            var embed = await LiftCdnProvider.ParseEmbedAsync(SerialFixture);

            Assert.NotNull(embed);
            Assert.NotNull(embed.Seasons);
            var seasons = embed.Seasons;
            Assert.Equal(2, seasons.Length);
            // the fixture lists season 2 first - the parser must sort ascending
            Assert.Equal(1, seasons[0].Season);
            Assert.Equal(2, seasons[1].Season);

            var s1 = seasons[0];
            Assert.NotNull(s1.Episodes);
            var ep1 = s1.Episodes![0];
            Assert.Equal(2, s1.Episodes!.Length);
            Assert.Equal("1", ep1.Episode);
            Assert.Contains("master.m3u8", ep1.Hls);
            // "delete" is filtered out of the audio names
            Assert.Equal(["Anilibria"], ep1.AudioNames!);
            Assert.True(ep1.Cc == null || ep1.Cc.Length == 0);

            var s2 = seasons[1];
            var ep2 = s2.Episodes![0];
            Assert.Equal(["Anilibria", "Japan Original"], ep2.AudioNames!);
            Assert.NotNull(ep2.Cc);
            Assert.Equal("Eng. full gen. - 1", ep2.Cc![0].Name);
            Assert.Contains("1228271.mpd", ep2.Dash);
        }

        [Fact]
        public async Task ParseEmbedAsync_Movie_SourceBlock() {
            var embed = await LiftCdnProvider.ParseEmbedAsync(MovieFixture);

            Assert.NotNull(embed);
            Assert.Null(embed.Seasons);
            Assert.NotNull(embed.Movie);
            var movie = embed.Movie;
            Assert.Contains("master.m3u8", movie.Hls);
            // dasha is preferred over dash
            Assert.Contains("DVVYEBD2", movie.Dash);
            // the makePlayer block's title is the fallback when meta carries no name
            Assert.Equal("Матрица", movie.Title);
            Assert.Equal(["Рус. Дублированный", "Eng.Original"], movie.AudioNames!);
            Assert.NotNull(movie.Cc);
            Assert.Equal(2, movie.Cc!.Length);
            Assert.Equal("Рус. полные gen. - 1", movie.Cc![0].Name);
        }

        [Fact]
        public async Task ParseEmbedAsync_NoMarker_ReturnsNull() {
            var embed = await LiftCdnProvider.ParseEmbedAsync("<html><body>nothing here</body></html>");

            Assert.Null(embed);
        }

        [Fact]
        public async Task SelectEpisode_MissingSeason_ReturnsNull() {
            var embed = await LiftCdnProvider.ParseEmbedAsync(SerialFixture);
            Assert.NotNull(embed?.Seasons);

            // videohub semantics: a season the embed doesn't carry yields nothing, no fallback
            Assert.Null(LiftCdnProvider.SelectEpisode(embed.Seasons!, season: 5, episode: null));
        }

        [Fact]
        public async Task SelectEpisode_MissingEpisode_ReturnsNull() {
            var embed = await LiftCdnProvider.ParseEmbedAsync(SerialFixture);

            Assert.Null(LiftCdnProvider.SelectEpisode(embed!.Seasons!, season: 1, episode: 99));
        }

        [Fact]
        public async Task SelectEpisode_NoRequest_PicksFirstSeasonFirstEpisode() {
            var embed = await LiftCdnProvider.ParseEmbedAsync(SerialFixture);
            var selection = LiftCdnProvider.SelectEpisode(embed!.Seasons!, null, null);

            // the fixture lists season 2 first - selection must still pick season 1 episode 1
            Assert.NotNull(selection);
            Assert.Equal(1, selection.Value.SeasonNumber);
            Assert.Equal("1", selection.Value.Episode.Episode);
        }

        [Fact]
        public void PostProcessPlaylist_CollapsesDuplicateMirrorGroups() {
            // the live friersen master repeats every rendition per mirror group (audio0 /
            // failover-audio-0) and repeats each variant per mirror - same shape as lordfilm's
            const string master = """
                #EXTM3U
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="audio0",NAME="Anilibria",DEFAULT=YES
                #EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="failover-audio-0",NAME="Anilibria",DEFAULT=YES
                #EXT-X-STREAM-INF:BANDWIDTH=2000000,AUDIO="failover-audio-0",RESOLUTION=1280x720
                https://hye1eaipby4w.interkh.com/a/720/index.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=2000000,AUDIO="audio0",RESOLUTION=1280x720
                https://hye1eaipby4w.interkh.com/a/720b/index.m3u8
                #EXT-X-STREAM-INF:BANDWIDTH=800000,AUDIO="audio0",RESOLUTION=640x360
                https://hye1eaipby4w.interkh.com/a/360/index.m3u8
                """;

            var result = CreateProvider().PostProcessPlaylist(master);

            Assert.NotNull(result);
            Assert.Equal(1, CountOf(result!, "GROUP-ID=\"audio0\""));
            Assert.DoesNotContain("failover-audio-0", result!);
            Assert.Equal(1, CountOf(result!, "RESOLUTION=1280x720"));
            // the dropped mirror variant's uri line goes with its stream-inf
            Assert.DoesNotContain("720b/index.m3u8", result!);
            Assert.Contains("720/index.m3u8", result!);
        }

        [Theory]
        [InlineData("https://hye1eaipby4w.interkh.com/07_28_26/master.m3u8", true)]
        [InlineData("https://vd01.okcdn.ru/video/master.m3u8", false)]
        public void CanHandleUri_InterkhZone(string uri, bool expected) {
            // interkh hosts rotate (hye1eaipby4w / fzbvbmcbajbbbb / ...) - match the zone
            Assert.Equal(expected, CreateProvider().CanHandleUri(uri));
        }

        [Fact]
        public void ProbeMpdQuality_MaxRepresentationHeightWins() {
            // dash spells quality as Representation height= attributes, not hls RESOLUTION=;
            // the AdaptationSet maxHeight is the ladder ceiling, not a pickable rendition - it
            // must not inflate the label (interkh friersen s1e1 carries maxHeight="1080")
            var mpd = """<AdaptationSet maxHeight="2160" contentType="video"><Representation height="720" width="1280" id="6"/><Representation height="1080" width="1920" id="7"/></AdaptationSet>""";

            Assert.Equal(1080, LiftCdnProvider.ProbeMpdQuality(mpd));
        }
    }
}
