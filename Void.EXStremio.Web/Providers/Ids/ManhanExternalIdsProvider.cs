using System.Text.Json.Serialization;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Ids {
    // manhan.one's external-ids api maps a title between id spaces:
    //   ?imdb_id=tt...        -> kinopoisk id
    //   ?kinopoisk_id=...     -> imdb id
    //   ?id=<tmdb id>         -> imdb + kinopoisk ids
    // misses come back as empty strings / "0" rather than http errors.
    // the kp id feeds the kp-keyed media providers through IdResolver's
    // IKinopoiskIdProvider chain (IdResolver caches the mapping).
    class ManhanExternalIdsProvider : IKinopoiskIdProvider {
        const string externalIdsUri = "https://api.manhan.one/externalids";
        const string kpPrefix = "kp";

        readonly IHttpClientFactory httpClientFactory;
        readonly ILogger<ManhanExternalIdsProvider> logger;

        public ManhanExternalIdsProvider(IHttpClientFactory httpClientFactory, ILogger<ManhanExternalIdsProvider> logger) {
            this.httpClientFactory = httpClientFactory;
            this.logger = logger;
        }

        public async Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default) {
            if (!imdbId.StartsWith("tt")) { return null; }

            var response = await QueryAsync("imdb_id", imdbId, cancellationToken);
            var kpId = response?.KinopoiskId;
            return string.IsNullOrWhiteSpace(kpId) || kpId == "0" ? null : kpPrefix + kpId;
        }

        // kp -> imdb; not part of IdResolver's chains yet, kept for callers that hold a kp id
        public async Task<string?> GetImdbIdFromKinopoiskIdAsync(string kinopoiskId, CancellationToken cancellationToken = default) {
            if (!long.TryParse(kinopoiskId, out _)) { return null; }

            var response = await QueryAsync("kinopoisk_id", kinopoiskId, cancellationToken);
            return string.IsNullOrWhiteSpace(response?.ImdbId) ? null : response.ImdbId;
        }

        // tmdb -> imdb; manhan's coverage here is sparse (misses answer with empty ids),
        // so IdResolver only reaches for it as a fallback
        public async Task<string?> GetImdbIdFromTmdbAsync(string tmdbId, CancellationToken cancellationToken = default) {
            if (!long.TryParse(tmdbId, out _)) { return null; }

            var response = await QueryAsync("id", tmdbId, cancellationToken);
            return string.IsNullOrWhiteSpace(response?.ImdbId) ? null : response.ImdbId;
        }

        async Task<ManhanExternalIds?> QueryAsync(string parameter, string value, CancellationToken cancellationToken) {
            var client = httpClientFactory.CreateClient();
            try {
                var json = await client.GetStringAsync($"{externalIdsUri}?{parameter}={Uri.EscapeDataString(value)}", cancellationToken);
                return await JsonSerializerExt.DeserializeAsync<ManhanExternalIds>(json);
            } catch (Exception ex) {
                logger.LogWarning("Manhan externalids lookup {Parameter}={Value} failed: {Message}", parameter, value, ex.Message);
                return null;
            }
        }

        class ManhanExternalIds {
            [JsonPropertyName("imdb_id")]
            public string? ImdbId { get; set; }

            [JsonPropertyName("kinopoisk_id")]
            public string? KinopoiskId { get; set; }
        }
    }
}