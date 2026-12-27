using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Kodik;
using Void.EXStremio.Web.Providers.Media.Kodik.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live kodik api (kodik-api.com, public token) and the
    // player chain end to end: /search -> embed page -> player script -> /ftor ->
    // caesar+base64-decoded solodcdn manifests. The streams are /stream/play-wrapped so
    // GetMedia can name the audio track after the dub studio.
    public class KodikCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        KodikCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new KodikCdnProvider(httpClientFactory, cache, NullLogger<KodikCdnProvider>.Instance);
        }

        static string DecodeProxiedUrl(string url) {
            Assert.StartsWith("/stream/play/", url);
            var b64 = Uri.UnescapeDataString(url["/stream/play/".Length..].Split('?')[0]);
            return Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt0409591"));
            Assert.True(provider.CanGetStreams("kp283290"));
            Assert.False(provider.CanGetStreams("9542"));
        }

        [Fact]
        public async Task GetStreams_Series_ByImdbId_ReturnsDubbedManifests() {
            var provider = CreateProvider();
            // Naruto - 220 episodes, several voice dubs (2x2, AniDUB, AniRise, OPRUS)
            var streams = await provider.GetStreams("tt0409591", season: 1, episode: 1);

            Assert.NotEmpty(streams);
            Assert.All(streams, s => {
                Assert.Equal("Kodik", s.ProviderName);
                Assert.Equal("kodik", s.CdnName);
                Assert.True(s.Quality is 240 or 360 or 480 or 720 or 1080, $"unexpected quality: {s.Quality}");
                Assert.False(string.IsNullOrWhiteSpace(s.Translation));

                var original = DecodeProxiedUrl(s.Url!);
                Assert.Contains("solodcdn.com", original);
                Assert.Contains(".m3u8", original);
            });
        }

        [Fact]
        public async Task GetStreams_Movie_ByImdbId_ReturnsManifests() {
            var provider = CreateProvider();
            // Spirited Away - a movie embed (kodikplayer.com/video/...)
            var streams = await provider.GetStreams("tt0245429");

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.Contains("solodcdn.com", DecodeProxiedUrl(s.Url!)));
        }

        [Fact]
        public async Task GetStreams_Frieren_RequestedSeasonBeatsApiOrder() {
            var provider = CreateProvider();
            // Frieren - kodik serves the seasons as separate materials and lists s2
            // before s1, so an s01e01 request must not land on the s2 material
            var s1e1 = await provider.GetStreams("tt22248376", season: 1, episode: 1);
            var s2e1 = await provider.GetStreams("tt22248376", season: 2, episode: 1);

            Assert.NotEmpty(s1e1);
            Assert.NotEmpty(s2e1);
            // the same dub playing a different episode must resolve to a different file
            var s1Urls = s1e1.Select(s => DecodeProxiedUrl(s.Url!)).ToHashSet();
            var s2Urls = s2e1.Select(s => DecodeProxiedUrl(s.Url!)).ToHashSet();
            Assert.Empty(s1Urls.Intersect(s2Urls));
            Assert.All(s1Urls.Concat(s2Urls), u => {
                Assert.Contains("solodcdn.com", u);
                Assert.Contains(".m3u8", u);
            });
        }

        [Fact]
        public void ResolveEmbedLink_PrefersEpisode_ThenSeason_ThenMaterialLink() {
            var dub = new KodikMaterial() {
                Link = "//kodikplayer.com/serial/53973/hash/720p",
                Seasons = new Dictionary<string, KodikSeason> {
                    ["1"] = new KodikSeason() {
                        Link = "//kodikplayer.com/season/94760/hash/720p",
                        Episodes = new Dictionary<string, string> {
                            ["1"] = "//kodikplayer.com/seria/1211482/hash/720p"
                        }
                    }
                }
            };

            // the requested episode has its own link
            Assert.Equal("//kodikplayer.com/seria/1211482/hash/720p",
                KodikCdnProvider.ResolveEmbedLink(dub, season: 1, episode: 1));
            // episode not enumerated - the season link still belongs to the right season
            Assert.Equal("//kodikplayer.com/season/94760/hash/720p",
                KodikCdnProvider.ResolveEmbedLink(dub, season: 1, episode: 5));
            // season not on this material - fall back to the material's serial embed
            Assert.Equal("//kodikplayer.com/serial/53973/hash/720p",
                KodikCdnProvider.ResolveEmbedLink(dub, season: 2, episode: 1));
            // no seasons at all (movie) - the material link stands
            Assert.Equal("//kodikplayer.com/serial/53973/hash/720p",
                KodikCdnProvider.ResolveEmbedLink(dub, season: null, episode: null));
        }

        [Fact]
        public async Task GetMedia_NamesAudioTrackAfterDubStudio() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt0409591", season: 1, episode: 1);
            Assert.NotEmpty(streams);
            var s = streams[0];

            // rebuild the play link the way the controller does
            var url = (string)s.Url!;
            var b64 = Uri.UnescapeDataString(url["/stream/play/".Length..].Split('?')[0]);
            var sourceUri = new Uri(Encoding.UTF8.GetString(Convert.FromBase64String(b64)));
            var query = url.Split('?', 2)[1];
            var quality = query.Split('&').First(x => x.StartsWith("quality="))["quality=".Length..];
            var link = new MediaLink(sourceUri, "kodik", MediaFormatType.HLS, quality);

            var media = await provider.GetMedia(link);
            var playlist = Assert.IsType<PlaylistMediaSource>(media);
            var text = Encoding.UTF8.GetString(playlist.Content);

            Assert.Contains("#EXT-X-MEDIA:TYPE=AUDIO", text);
            Assert.Contains($"NAME=\"{s.Translation}\"", text);
        }

        [Fact]
        public async Task GetStreams_UnknownId_ReturnsEmpty() {
            var provider = CreateProvider();

            var streams = await provider.GetStreams("tt99999999");

            Assert.Empty(streams);
        }
    }
}