using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // Tests the pure post-processing in StreamAggregator.Finalize: the hd filter,
    // one-provider-per-cdn dedupe, binge-group stamping and the sort order.
    // All streams use absolute urls so the HttpRequest (only used to absolutize
    // relative urls) is never touched and can be null.
    public class StreamAggregatorFinalizeTests {
        static MediaStream Stream(string cdn, string provider, int quality, string? url = null) {
            return new MediaStream {
                CdnName = cdn,
                ProviderName = provider,
                Quality = quality,
                Name = $"[{provider}]\n[{quality}p]",
                Url = url ?? $"http://cdn.example.com/{provider}/{quality}.m3u8"
            };
        }

        [Fact]
        public void Finalize_DropsSubHd_WhenHdExists() {
            var streams = new List<MediaStream> {
                Stream("a", "A", 2160),
                Stream("a", "A", 1080),
                Stream("a", "A", 720),
                Stream("a", "A", 480),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Equal([2160, 1080, 720], result.Select(x => x.Quality).ToArray());
        }

        [Fact]
        public void Finalize_KeepsAllSubHd_WhenNoHdAndNoUnknown() {
            var streams = new List<MediaStream> {
                Stream("a", "A", 480),
                Stream("a", "A", 360),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Equal(2, result.Count);
        }

        [Fact]
        public void Finalize_UnknownQualitySurvivesHdFilter() {
            // quality 0 (unknown) counts as hd for the purpose of the filter, and is never dropped
            var streams = new List<MediaStream> {
                Stream("a", "A", 0),
                Stream("a", "A", 480),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Single(result);
            Assert.Equal(0, result[0].Quality);
        }

        [Fact]
        public void Finalize_KeepsOneProviderPerCdn() {
            var streams = new List<MediaStream> {
                Stream("x", "Alpha", 1080),
                Stream("x", "Beta", 1080),
                Stream("x", "Beta", 720),
            };

            var result = StreamAggregator.Finalize(null, streams);

            // Alpha is the first provider for cdn "x"; Beta's streams are removed
            Assert.All(result, s => Assert.Equal("Alpha", s.ProviderName));
            Assert.Equal(1, result.Count);
        }

        [Fact]
        public void Finalize_DedupesPerCdn_NotAcrossCdns() {
            var streams = new List<MediaStream> {
                Stream("x", "Alpha", 1080),
                Stream("x", "Beta", 1080),
                Stream("y", "Gamma", 1080),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Contains(result, s => s.CdnName == "x" && s.ProviderName == "Alpha");
            Assert.Contains(result, s => s.CdnName == "y" && s.ProviderName == "Gamma");
            Assert.DoesNotContain(result, s => s.ProviderName == "Beta");
        }

        [Fact]
        public void Finalize_KeepsAlphabeticallyFirstProviderPerCdn_RegardlessOfInputOrder() {
            // Beta comes first in the list - the Parallel.ForEachAsync completion order that
            // produced it must not decide the winner
            var streams = new List<MediaStream> {
                Stream("x", "Beta", 1080),
                Stream("x", "Alpha", 1080),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Single(result);
            Assert.Equal("Alpha", result[0].ProviderName);
        }

        [Fact]
        public void Finalize_EqualRankStreams_UseDeterministicTieBreakers() {
            // same cdn + quality: List.Sort is unstable, so the tie must be broken by
            // name/title/url - here the url decides, independently of the input order
            var streams = new List<MediaStream> {
                Stream("x", "Alpha", 1080, "http://cdn/zzz.m3u8"),
                Stream("x", "Alpha", 1080, "http://cdn/aaa.m3u8"),
                Stream("x", "Alpha", 1080, "http://cdn/mmm.m3u8"),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Equal(
                ["http://cdn/aaa.m3u8", "http://cdn/mmm.m3u8", "http://cdn/zzz.m3u8"],
                result.Select(x => x.Url!).ToArray());
        }

        [Fact]
        public void Finalize_SortsByCdnThenQualityDescending() {
            var streams = new List<MediaStream> {
                Stream("veoveo", "V", 0),
                Stream("allohatv", "Alloha", 720),
                Stream("allohatv", "Alloha", 2160),
                Stream("allohatv", "Alloha", 1080),
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Equal(
                ["allohatv", "allohatv", "allohatv", "veoveo"],
                result.Select(x => x.CdnName!).ToArray());
            Assert.Equal([2160, 1080, 720, 0], result.Select(x => x.Quality).ToArray());
        }

        [Fact]
        public void Finalize_StampsBingeGroup() {
            var streams = new List<MediaStream> {
                new MediaStream { CdnName = "allohatv", ProviderName = "Alloha", Quality = 1080, Translation = "Dub", Url = "http://x/a.m3u8" }
            };

            var result = StreamAggregator.Finalize(null, streams);

            Assert.Equal("exstremio | allohatv | 1080 | Dub", result[0].BehaviorHints!.BingeGroup);
        }
    }
}