using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Kodik.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Kodik {
    // Resolves imdb -> kinopoisk ids through the kodik search api - every result entry
    // carries the kinopoisk_id of the title, so one form post answers the lookup without
    // a title search (kinopoisk's own suggest endpoint rejects raw imdb ids) and without
    // the sso-walled kinopoisk.ru web search. The kp-keyed providers rely on this: the
    // aggregator only hands them ids once a kp id has been resolved.
    // IdResolver caches the mapping, so no cache of its own here.
    class KodikIdProvider : IKinopoiskIdProvider {
        const string searchUri = "https://kodik-api.com/search";
        const string kpPrefix = "kp";

        readonly IHttpClientFactory httpClientFactory;
        readonly string apiKey;
        readonly ILogger<KodikIdProvider> logger;

        public KodikIdProvider(IHttpClientFactory httpClientFactory, ILogger<KodikIdProvider> logger) {
            this.httpClientFactory = httpClientFactory;
            this.logger = logger;
            apiKey = Environment.GetEnvironmentVariable("KODIK_API_KEY") ?? KodikCdnProvider.defaultApiKey;
        }

        public async Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default) {
            if (!imdbId.StartsWith("tt")) { return null; }

            var client = httpClientFactory.CreateClient();
            var form = new Dictionary<string, string> {
                ["token"] = apiKey,
                ["imdb_id"] = imdbId,
                ["limit"] = "3"
            };

            using var response = await client.PostAsync(searchUri, new FormUrlEncodedContent(form), cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("KodikId: search for {ImdbId} failed: {StatusCode}", imdbId, (int)response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var searchResponse = await JsonSerializerExt.DeserializeAsync<KodikSearchResponse>(json);

            // every dub entry of a title carries the same kinopoisk id - the first one wins
            var kpId = searchResponse?.Results?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.KinopoiskId))?.KinopoiskId;
            return string.IsNullOrWhiteSpace(kpId) ? null : kpPrefix + kpId;
        }
    }
}