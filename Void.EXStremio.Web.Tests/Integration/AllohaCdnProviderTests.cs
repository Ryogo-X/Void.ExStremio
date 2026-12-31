using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Alloha;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Integration {
    // the edge burns a per-IP /bnsi quota (~dozens of shots per window, minutes long); parallel
    // tests minting simultaneously burn it and all fail. serialize so each test gets a clean budget
    [CollectionDefinition("AllohaSerial")]
    public class AllohaSerialCollection { }

    // Integration tests: mint a real alloha session over pure http (api.alloha.tv catalog ->
    // token_movie -> player page viewporti/actId -> /bnsi hls ladder) and assert the emitted
    // stream urls. The mint retries the round-robining edge fleet, so keep the cases lean.
    [Collection("AllohaSerial")]
    public class AllohaCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();
        // one shared provider across the serialized collection: kp301 is minted once (GetMedia and
        // the kp test share the cache), halving the per-IP /bnsi burn that otherwise drains the
        // window between back-to-back tests
        static readonly AllohaCdnProvider SharedProvider = CreateProvider();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient(nameof(AllohaCdnProvider));
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        static AllohaCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new AllohaCdnProvider(httpClientFactory, cache, new FileLogger());
        }

        class FileLogger : Microsoft.Extensions.Logging.ILogger<AllohaCdnProvider> {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel level) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
                System.IO.File.AppendAllText(@"C:\Users\Ryogo\AppData\Local\Temp\opencode\alloha-test.log",
                    $"[{level}] {formatter(state, exception)}{(exception == null ? "" : "\n" + exception)}\n");
            }
        }

        static string DecodeStreamUrl(string? url) {
            const string prefix = "/stream/play/";
            Assert.StartsWith(prefix, url);
            var encoded = url!.Substring(prefix.Length);
            var question = encoded.IndexOf('?');
            if (question >= 0) { encoded = encoded.Substring(0, question); }
            return Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(encoded)));
        }

        // MintAsync tries up to three hosts (catalog + two stable fallbacks), direct fire with one
        // immediate retry per host - fast when healthy. this is the backstop for a title whose
        // hosts all missed: wait 10s and try once more
        // the edge fleet flaps 200/404 on a minutes scale with deep bad windows; a single mint round
        // (3 hosts x 2 shots) can miss entirely. 3 attempts total with 5s spacing - worst case ~25-30s;
        // when the fleet is healthy the first attempt succeeds and there is no delay
        static async Task<MediaStream[]> GetStreamsResilient(AllohaCdnProvider provider, string id, int? season = null, int? episode = null) {
            var streams = Array.Empty<MediaStream>();
            for (var attempt = 0; attempt < 3; attempt++) {
                streams = await provider.GetStreams(id, season, episode);
                if (streams.Length > 0) { return streams; }
                if (attempt < 2) { await Task.Delay(5_000); }
            }
            return streams;
        }

        [Fact]
        public void BcChaChaSeal_MatchesOpenSslLiveEdge() {
            // openssl s_client against the live edge: known key/iv/plaintext/aad -> expected ct||tag
            var cKey = Convert.FromHexString("04B03256F670875EC2A9228CF5D280BFBF597E639C1A708E9971D24A27A92086");
            var cIv = Convert.FromHexString("5BD4D59C53891525BC1E10BC");
            var plain = Convert.FromHexString("1400000C3ED6CA97306E584AD36F8C25");
            var aad = Convert.FromHexString("00000000000000001603030010");
            var expected = Convert.FromHexString("F105CEF6B66973C8A988AB9C953B93724262EFD67B7DC689F04E52AB540CD05F");
            var c = new Org.BouncyCastle.Crypto.Modes.ChaCha20Poly1305();
            c.Init(true, new Org.BouncyCastle.Crypto.Parameters.ParametersWithIV(
                new Org.BouncyCastle.Crypto.Parameters.KeyParameter(cKey), cIv));
            c.ProcessAadBytes(aad, 0, aad.Length);
            var outBuf = new byte[plain.Length + 16];
            int n = c.ProcessBytes(plain, 0, plain.Length, outBuf, 0);
            n += c.DoFinal(outBuf, n);
            var got = outBuf.AsSpan(0, n).ToArray();
            Assert.Equal(expected, got);
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = SharedProvider;

            Assert.True(provider.CanGetStreams("tt1375666"));
            Assert.True(provider.CanGetStreams("kp301"));
            Assert.False(provider.CanGetStreams("301"));
        }

        [Fact]
        public async Task GetStreams_Movie_ByKpId_ReturnsUserplayMasters() {
            var provider = SharedProvider;
            var streams = await GetStreamsResilient(provider, "kp301"); // Матрица - 17 voice-overs, up to 2160p

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                var original = DecodeStreamUrl(s.Url);
                Assert.StartsWith("https://", original);
                Assert.Contains("userplay.live", original);
                Assert.Equal("Alloha", s.ProviderName);
                Assert.Equal("alloha", s.CdnName);
                Assert.True(s.Quality > 0, $"expected a quality, got {s.Quality}");
            });
            // the per-track streams must survive the aggregator's cdn+name+title dedupe
            Assert.True(streams.Length > 1, $"expected multiple voice-overs, got {streams.Length}");
        }

        [Fact]
        public async Task GetStreams_Movie_ByImdbId_ReturnsUserplayMasters() {
            var provider = SharedProvider;
            var streams = await GetStreamsResilient(provider, "tt1375666"); // Inception

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains("userplay.live", DecodeStreamUrl(s.Url)));
        }

        [Fact]
        public async Task GetStreams_Serial_ByImdbId_ReturnsUserplayMasters() {
            // Game of Thrones - 8 seasons, the page carries a fileList season->episode->act map;
            // the default mint uses the page's active act
            var provider = SharedProvider;
            var streams = await GetStreamsResilient(provider, "tt0944947");

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains("userplay.live", DecodeStreamUrl(s.Url)));
        }

        [Fact]
        public async Task GetStreams_Serial_SeasonEpisode_SelectsMappedAct() {
            // GoT season 1 episode 1: the catalog hands out the season=1 embed, ParseSerialActs maps
            // (1,1) to the best act for that episode, and the mint fires that act - exercises the
            // whole season/episode selection path end-to-end
            var provider = SharedProvider;
            var streams = await GetStreamsResilient(provider, "tt0944947", season: 1, episode: 1);

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains("userplay.live", DecodeStreamUrl(s.Url)));
        }

        [Fact]
        public async Task Catalog_Serial_GameOfThrones_Resolves_WithSeasonIframe() {
            // fleet-independent: the catalog API resolves GoT by imdb with a token_movie, the main
            // embed, and a per-season embed carrying &season=N - the leg the mint depends on, tested
            // separately from the flaky /bnsi edge
            var provider = SharedProvider;
            var catalog = await provider.FetchCatalogAsync("tt0944947", 1, CancellationToken.None);

            Assert.NotNull(catalog);
            Assert.False(string.IsNullOrWhiteSpace(catalog.Value.TokenMovie));
            Assert.False(string.IsNullOrWhiteSpace(catalog.Value.IframeUrl));
            Assert.Contains("token_movie=", catalog.Value.IframeUrl);
            // season=1 embed carries the season param so the page context matches the episode act
            Assert.Contains("season=1", catalog.Value.IframeUrl);
        }

        [Fact]
        public void ParseSerialActs_ExtractsBestActPerEpisode() {
            // deterministic, no network: the page's fileList JSON maps season->episode->translation->act;
            // ParseSerialActs picks the best act per (season, episode) by uhd then id_quality
            // the real page carries several JSON.parse('{...}') calls - mediaMetadata first - so the
            // parser must anchor on the fileList assignment, not grab the first JSON
            var html = "const mediaMetadata = JSON.parse('{\"poster\":\"x\"}');const controls = JSON.parse('{\"ads\":1}');const fileList = JSON.parse('{\"type\":\"serial\",\"active\":{\"id\":889443},\"all\":{\"1\":{\"10\":{\"t66\":{\"id\":882797,\"uhd\":1,\"id_quality\":1},\"t34\":{\"id\":883509,\"uhd\":0,\"id_quality\":2}},\"1\":{\"t66\":{\"id\":1477415,\"uhd\":1,\"id_quality\":7}}}}}')";
            var map = AllohaCdnProvider.ParseSerialActs(html);

            Assert.Equal(2, map.Count);
            // ep 10: uhd=1/q=1 beats uhd=0/q=2
            Assert.Equal(882797, map[(1, 10)]);
            // ep 1: only one act
            Assert.Equal(1477415, map[(1, 1)]);
        }

        [Fact]
        public async Task GetStreams_TitleNotInCatalog_ReturnsEmpty() {
            var provider = SharedProvider;
            var streams = await provider.GetStreams("tt9999999");

            Assert.Empty(streams);
        }

        [Fact]
        public async Task GetMedia_Master_ReturnsRewrittenPlaylist_ThenVariantFetches() {
            // full chain beyond the mint: GetStreams -> decode the master uri -> GetMedia(master)
            // returns a playlist whose variant/segment uris are rewritten back through /stream/play
            // -> decode the first variant and GetMedia it (falls back to lastSession headers).
            var provider = SharedProvider;
            var streams = await GetStreamsResilient(provider, "kp301");
            Assert.NotEmpty(streams);

            var masterUrl = DecodeStreamUrl(streams[0].Url);
            var masterLink = new MediaLink(new Uri(masterUrl), "alloha", MediaFormatType.HLS, "0");
            Assert.True(provider.CanGetMedia(masterLink));

            var masterSource = await provider.GetMedia(masterLink);
            Assert.IsType<PlaylistMediaSource>(masterSource);
            var playlist = Encoding.UTF8.GetString(((PlaylistMediaSource)masterSource).Content);
            Assert.Contains("#EXTM3U", playlist);
            // every variant/segment uri must be rewritten back through /stream/play
            Assert.Matches("/stream/play/[A-Za-z0-9%]+", playlist);

            // decode the first rewritten variant and fetch it through GetMedia (lastSession fallback)
            var variantMatch = Regex.Match(playlist, "/stream/play/([^?\\s\"']+)\\?");
            Assert.True(variantMatch.Success, "playlist had no rewritten variant uri");
            var variantUrl = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(variantMatch.Groups[1].Value)));
            Assert.StartsWith("https://", variantUrl);

            var variantLink = new MediaLink(new Uri(variantUrl), "alloha", MediaFormatType.HLS, "0");
            var variantSource = await provider.GetMedia(variantLink);
            Assert.NotNull(variantSource);
        }

    }
}
