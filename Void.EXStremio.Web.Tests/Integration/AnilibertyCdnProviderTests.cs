using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Aniliberty;

namespace Void.EXStremio.Web.Tests.Integration {
    // Integration tests: hit the live AniLiberty api (aniliberty.top, keyless).
    // Flow: /app/search/releases?query=<title> -> best-scoring release ->
    // /anime/releases/{alias}?include=episodes -> direct hls links on cache.libria.fun.
    // Releases are matched by title (no imdb/kp ids on the api), so the tests feed the
    // meta the way the StreamController does.
    public class AnilibertyCdnProviderTests {
        static readonly IHttpClientFactory httpClientFactory = CreateHttpClientFactory();

        static IHttpClientFactory CreateHttpClientFactory() {
            var services = new ServiceCollection();
            services.AddHttpClient();
            return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
        }

        AnilibertyCdnProvider CreateProvider() {
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new AnilibertyCdnProvider(httpClientFactory, cache, NullLogger<AnilibertyCdnProvider>.Instance);
        }

        static ExtendedMeta Meta(string name, int year, params string[] alternativeTitles) {
            var meta = new ExtendedMeta { Name = name, Year = year.ToString() };
            foreach (var alternativeTitle in alternativeTitles) {
                meta.AlternativeTitles.Add(alternativeTitle);
            }
            return meta;
        }

        [Fact]
        public void CanGetStreams_ImdbAndKpIds() {
            var provider = CreateProvider();

            Assert.True(provider.CanGetStreams("tt1375666"));
            Assert.True(provider.CanGetStreams("kp447301"));
            Assert.False(provider.CanGetStreams("9542"));
        }

        [Fact]
        public async Task GetStreams_NoMeta_ReturnsEmpty() {
            var provider = CreateProvider();

            var streams = await provider.GetStreams("tt28663280", season: 1, episode: 1);

            Assert.Empty(streams);
        }

        [Fact]
        public async Task GetStreams_Series_ByEnglishTitle_ReturnsHighestQualityOnly() {
            var provider = CreateProvider();
            // Frieren: Beyond Journey's End - matched via the romaji alternative title
            var streams = await provider.GetStreams("tt28663280", season: 1, episode: 1,
                meta: Meta("Frieren: Beyond Journey's End", 2023, "Sousou no Frieren"));

            // one dub (RU) - only its highest resolution tier is exposed
            Assert.Single(streams);
            var s = streams[0];
            Assert.True(s.Quality is 480 or 720 or 1080, $"unexpected quality: {s.Quality}");
            Assert.Equal("aniliberty", s.CdnName);
            Assert.Equal("AniLiberty", s.ProviderName);
            // direct cdn urls - no proxy wrapping
            Assert.StartsWith("https://cache.libria.fun/", s.Url);
            Assert.Contains(".m3u8", s.Url);
        }

        [Fact]
        public async Task GetStreams_Series_ByRussianTitle_ReturnsQualities() {
            var provider = CreateProvider();
            // the AniLibria-style russian title cinemeta carries - AniLiberty's search index
            // only knows its own release names, not the IRZ distributor title
            var streams = await provider.GetStreams("tt28663280", season: 1, episode: 5,
                meta: Meta("Провожающая в последний путь Фрирен", 2023));

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.StartsWith("https://cache.libria.fun/", s.Url));
        }

        [Fact]
        public async Task GetStreams_Movie_ReturnsSingleEpisodeQualities() {
            var provider = CreateProvider();
            // Suzume no Tojimari - a one-shot movie
            var streams = await provider.GetStreams("tt15579454",
                meta: Meta("Suzume no Tojimari", 2023, "Suzume"));

            Assert.NotEmpty(streams);
            Assert.All(streams, s => Assert.StartsWith("https://cache.libria.fun/", s.Url));
        }

        [Fact]
        public async Task GetStreams_UnknownEpisode_ReturnsEmpty() {
            var provider = CreateProvider();
            var streams = await provider.GetStreams("tt28663280", season: 1, episode: 999,
                meta: Meta("Frieren: Beyond Journey's End", 2023, "Sousou no Frieren"));

            Assert.Empty(streams);
        }

        [Fact]
        public async Task GetStreams_SecondSeason_ReturnsEmpty() {
            var provider = CreateProvider();
            // AniLiberty releases are per-season works - season 2+ has nothing to serve
            var streams = await provider.GetStreams("tt28663280", season: 2, episode: 1,
                meta: Meta("Frieren: Beyond Journey's End", 2023, "Sousou no Frieren"));

            Assert.Empty(streams);
        }
    }
}