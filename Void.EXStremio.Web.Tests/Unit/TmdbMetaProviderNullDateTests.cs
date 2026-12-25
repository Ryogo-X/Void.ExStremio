using System.Net;
using System.Text;
using Void.EXStremio.Web.Providers.Metadata;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: stubs the TMDB api so the null-date paths (release_date: "" for movies,
    // missing first_air_date for series) are exercised without network access.
    public class TmdbMetaProviderNullDateTests {
        // minimal IHttpClientFactory backed by canned responses, routed by url path
        class StubFactory : IHttpClientFactory {
            public HttpClient CreateClient(string name) => new HttpClient(new StubHandler());
        }

        class StubHandler : HttpMessageHandler {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
                var isTv = request.RequestUri!.AbsolutePath.Contains("/tv/");
                // a movie with no release date (tmdb sends an empty string) and a series with no first air date
                var json = isTv
                    ? """{"id":62560,"name":"Breaking Bad","first_air_date":"","last_air_date":"","external_ids":{"imdb_id":"tt0903747"}}"""
                    : """{"id":27205,"title":"Inception","release_date":"","external_ids":{"imdb_id":"tt1375666"}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) {
                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                });
            }
        }

        static TmdbMetaProvider CreateProvider() {
            return new TmdbMetaProvider(new StubFactory(), new TmdbConfig("test-key"));
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_MovieWithoutReleaseDate_ReturnsNullYear() {
            var meta = await CreateProvider().GetAdditionalMetadataAsync("movie", "tmdb27205");

            Assert.NotNull(meta);
            Assert.Equal("Inception", meta.Name);
            Assert.Null(meta.Year);
            Assert.Equal("tt1375666", meta.ImdbId);
        }

        [Fact]
        public async Task GetAdditionalMetadataAsync_SeriesWithoutFirstAirDate_ReturnsNullYears() {
            var meta = await CreateProvider().GetAdditionalMetadataAsync("series", "tmdb62560");

            Assert.NotNull(meta);
            Assert.Equal("Breaking Bad", meta.Name);
            Assert.Null(meta.Year);
            Assert.Null(meta.StartYear);
            Assert.Null(meta.EndYear);
        }
    }
}