using System.Text;
using System.Text.Json;
using Void.EXStremio.Web.Providers.Media.Zetflix;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests for the zetflix parsers - offline, against fixture payloads shaped like the
    // live obrut player payload and the videodb.php playerjs config.
    public class ZetflixParserTests {
        [Fact]
        public void EncodeKp_MatchesInventory() {
            // 447301 (inception) -> xAzM3QDN per the inventory
            Assert.Equal("xAzM3QDN", ZetflixCdnProvider.EncodeKp(447301));
        }

        [Fact]
        public void DecodeObrutPayload_StripsDecoysAndPads() {
            var json = """{"file":[{"title":"Дублирование","file":"[1080p]https://cdn/1080.mp4,[720p]https://cdn/720.mp4"}]}""";
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            // decoy runs interleaved + a prefix before the eyJ marker
            var playerData = "junk" + b64.Insert(10, "//dC90L3Q=").Insert(20, "//by9vL28=");

            var decoded = ZetflixCdnProvider.DecodeObrutPayload(playerData);

            Assert.NotNull(decoded);
            Assert.Equal(json, decoded);
        }

        [Fact]
        public void DecodeObrutPayload_NoEyJ_ReturnsNull() {
            Assert.Null(ZetflixCdnProvider.DecodeObrutPayload("no marker here"));
            Assert.Null(ZetflixCdnProvider.DecodeObrutPayload(""));
        }

        [Fact]
        public void TryExtractBalanced_NestedBracesInStrings() {
            var text = """prefix {"file":[{"title":"a{b}c","file":"x"}],"n":1} suffix""";

            Assert.True(ZetflixCdnProvider.TryExtractBalanced(text, out var json));
            Assert.Equal("""{"file":[{"title":"a{b}c","file":"x"}],"n":1}""", json);
        }

        [Fact]
        public void BuildObrutStreams_Movie_VoicesAndQualities() {
            var root = Parse("""
                {"file":[
                    {"title":"Дублирование","file":"[360p]https://cdn/360.mp4,[1080p]https://cdn/1080.mp4"},
                    {"title":"Оригинал","file":"[720p]https://cdn/720.m3u8"}
                ]}
                """);

            var streams = ZetflixCdnProvider.BuildObrutStreams(root, 1, null, null);

            Assert.Equal(3, streams.Count);
            Assert.Equal(1080, streams[1].Quality);
            Assert.Equal("[Zetflix]\n[1080p]", streams[1].Name);
            Assert.Equal("Дублирование", streams[1].Translation);
            // no meta -> the voice alone is the title
            Assert.Equal("Дублирование", streams[1].Title);
            Assert.StartsWith("/stream/proxy/", streams[0].Url);
        }

        [Fact]
        public void BuildObrutStreams_Serial_PicksSeasonAndEpisode() {
            var root = Parse("""
                {"file":[
                    {"title":"1 сезон","folder":[
                        {"title":"1 серия","folder":[{"title":"Озвучка","file":"[1080p]https://cdn/s1e1.mp4"}]},
                        {"title":"2 серия","folder":[{"title":"Озвучка","file":"[1080p]https://cdn/s1e2.mp4"}]}
                    ]},
                    {"title":"2 сезон","folder":[
                        {"title":"1 серия","folder":[{"title":"Озвучка","file":"[1080p]https://cdn/s2e1.mp4"}]}
                    ]}
                ]}
                """);

            var streams = ZetflixCdnProvider.BuildObrutStreams(root, 2, 1, null);

            Assert.Single(streams);
            // the voice travels in the title (the aggregator dedupes on name+title)
            Assert.Equal("S2 E1 [Озвучка]", streams[0].Title);
            Assert.Equal("/stream/proxy/aHR0cHM6Ly9jZG4vczJlMS5tcDQ=", streams[0].Url);
        }

        [Fact]
        public void BuildObrutStreams_SerialEpisodeFallback_FirstEpisode() {
            var root = Parse("""
                {"file":[
                    {"title":"1 сезон","folder":[
                        {"title":"5 серия","folder":[{"title":"Озвучка","file":"[1080p]https://cdn/e5.mp4"}]}
                    ]}
                ]}
                """);

            // episode 1 isn't in the tree - the first one is used
            var streams = ZetflixCdnProvider.BuildObrutStreams(root, 1, 1, null);

            Assert.Single(streams);
            Assert.Equal("/stream/proxy/aHR0cHM6Ly9jZG4vZTUubXA0", streams[0].Url);
        }

        [Fact]
        public void ParsePlayerjsEmbed_Movie_UnquotedKeys() {
            var html = """
                <script>new Playerjs({
                file:[{title: "Дублирование", file: "[360p]https://cdn/360.mp4,[1080p]https://cdn/1080.mp4", poster: "https://cdn/p.jpg"}],
                });</script>
                """;

            var embed = ZetflixCdnProvider.ParsePlayerjsEmbed(html);

            Assert.NotNull(embed);
            Assert.True(embed!.Movie);
            Assert.Single(embed.Pl!);
            Assert.Equal("Дублирование", embed.Pl![0].Title);
            Assert.Contains("[1080p]https://cdn/1080.mp4", embed.Pl![0].File);
        }

        [Fact]
        public void ParsePlayerjsEmbed_Serial_EpisodesInFolder() {
            var html = """
                <script>new Playerjs({
                file:[{title: "Озвучка", folder:[{comment: "1 серия", file: "[1080p]https://cdn/e1.mp4"},{comment: "2 серия", file: "[1080p]https://cdn/e2.mp4"}]}],
                });</script>
                """;

            var embed = ZetflixCdnProvider.ParsePlayerjsEmbed(html);

            Assert.NotNull(embed);
            Assert.False(embed!.Movie);
            Assert.Single(embed.Pl!);
            Assert.Equal(2, embed.Pl![0].Folder!.Length);
            Assert.Equal("2 серия", embed.Pl![0].Folder![1].Comment);
        }

        [Fact]
        public void AddQualityStreams_UnescapedSlashesAndAuto() {
            var streams = new List<Models.MediaStream>();
            // json-escaped slashes as they appear in the raw obrut payload text
            ZetflixCdnProvider.AddQualityStreams(streams, """[1080p]https:\/\/cdn\/1080.m3u8,[720p]https:\/\/cdn\/720.m3u8""", null, 1, null, null);

            Assert.Equal(2, streams.Count);
            Assert.Equal(1080, streams[0].Quality);
            Assert.Equal("https://cdn/1080.m3u8", Decode(streams[0].Url!));
        }

        [Fact]
        public void AddQualityStreams_NoTags_AutoFallback() {
            var streams = new List<Models.MediaStream>();
            ZetflixCdnProvider.AddQualityStreams(streams, "[Авто]https://cdn/auto.m3u8", null, 1, null, null);

            Assert.Single(streams);
            Assert.Equal(0, streams[0].Quality);
            Assert.Equal("https://cdn/auto.m3u8", Decode(streams[0].Url!));
        }

        [Fact]
        public void PickEpisode_MatchesCommentNumber_FallsBackToFirst() {
            var folder = new[] {
                new Providers.Media.Zetflix.Models.ZetflixPlayerjsEpisode() { Comment = "1 серия", File = "e1" },
                new Providers.Media.Zetflix.Models.ZetflixPlayerjsEpisode() { Comment = "5 серия", File = "e5" }
            };

            Assert.Equal("e5", ZetflixCdnProvider.PickEpisode(folder, 5)!.File);
            // episode 3 isn't in the tree - the first one is used
            Assert.Equal("e1", ZetflixCdnProvider.PickEpisode(folder, 3)!.File);
            Assert.Equal("e1", ZetflixCdnProvider.PickEpisode(folder, null)!.File);
            Assert.Null(ZetflixCdnProvider.PickEpisode(null, 1));
        }

        static JsonElement Parse(string json) {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }

        static string Decode(string proxyUrl) {
            return Encoding.UTF8.GetString(Convert.FromBase64String(proxyUrl.Substring("/stream/proxy/".Length)));
        }
    }
}