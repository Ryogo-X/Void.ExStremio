using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Ids;
using Void.EXStremio.Web.Providers.Metadata;

namespace Void.EXStremio.Web.Services {
    // Resolves alternate ids (kinopoisk, provider-specific custom ids) for a source id
    // and caches the results, including negative entries for failed lookups.
    public class IdResolver {
        readonly IServiceProvider serviceProvider;
        readonly IMemoryCache cache;
        readonly ProviderCircuitBreaker circuitBreaker;
        readonly ILogger<IdResolver> logger;

        readonly string CACHE_KEY_ID_MAPPING;

        public IdResolver(IServiceProvider serviceProvider, IMemoryCache cache, ProviderCircuitBreaker circuitBreaker, ILogger<IdResolver> logger) {
            this.serviceProvider = serviceProvider;
            this.cache = cache;
            this.circuitBreaker = circuitBreaker;
            this.logger = logger;

            CACHE_KEY_ID_MAPPING = "MAPPINGS:[type]:[id]";
        }

        public async Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default) {
            var ckMapping = CACHE_KEY_ID_MAPPING
                .Replace("[type]", "imdb")
                .Replace("[id]", imdbId);
            string? kpId = null;
            if (!cache.TryGetValue<string>(ckMapping, out kpId)) {
                var providers = serviceProvider.GetServices<IKinopoiskIdProvider>();
                foreach (var provider in providers) {
                    var providerName = provider.GetType().Name;
                    if (!circuitBreaker.IsAvailable(providerName)) {
                        logger.LogDebug("{ProviderName} circuit open - skipping KP id lookup", providerName);
                        continue;
                    }

                    try {
                        kpId = await provider.GetKinopoiskIdAsync(imdbId, cancellationToken);
                        circuitBreaker.RecordSuccess(providerName);
                    } catch (Exception ex) {
                        circuitBreaker.RecordFailure(providerName);
                        logger.LogError($"{providerName} error retrieving KP id.\n{ex}");
                    }

                    if (!string.IsNullOrWhiteSpace(kpId)) { break; }
                }

                if (!string.IsNullOrWhiteSpace(kpId)) {
                    cache.Set(ckMapping, kpId, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Id });
                } else {
                    // negative cache - avoid hammering id providers on repeated failures
                    kpId = string.Empty;
                    cache.Set(ckMapping, kpId, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                    logger.LogWarning($"Not able to retrieve KP id for (id: {imdbId})");
                }
            }

            return string.IsNullOrWhiteSpace(kpId) ? null : kpId;
        }

        // catalog addons (e.g. the tmdb elfhosted one) address series/movies by "tmdb:<id>";
        // the media providers only speak imdb/kp, so map tmdb ids back to imdb via tmdb
        public async Task<string?> GetImdbIdFromTmdbAsync(string tmdbId, string type, CancellationToken cancellationToken = default) {
            var ckMapping = "MAPPINGS:TMDB:[id]".Replace("[id]", tmdbId);
            string? imdbId = null;
            if (!cache.TryGetValue<string>(ckMapping, out imdbId)) {
                try {
                    var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
                    var tmdbConfig = serviceProvider.GetRequiredService<TmdbConfig>();
                    var apiType = type == "movie" ? "movie" : "tv";
                    var client = httpClientFactory.CreateClient();
                    var json = await client.GetStringAsync($"https://api.themoviedb.org/3/{apiType}/{tmdbId}/external_ids?api_key={tmdbConfig.ApiKey}", cancellationToken);
                    imdbId = JsonDocument.Parse(json).RootElement.GetProperty("imdb_id").GetString();
                } catch (Exception ex) {
                    logger.LogDebug("Tmdb imdb-id lookup failed for tmdb {Id}: {Message}", tmdbId, ex.Message);
                    imdbId = null;
                }

                // manhan's external-ids api answers tmdb lookups too (sparse coverage) -
                // use it as a fallback before giving up
                if (string.IsNullOrWhiteSpace(imdbId)) {
                    var manhan = serviceProvider.GetServices<IKinopoiskIdProvider>()
                        .OfType<ManhanExternalIdsProvider>()
                        .FirstOrDefault();
                    if (manhan != null) {
                        imdbId = await manhan.GetImdbIdFromTmdbAsync(tmdbId, cancellationToken);
                    }
                }

                if (!string.IsNullOrWhiteSpace(imdbId)) {
                    cache.Set(ckMapping, imdbId, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Id });
                } else {
                    // negative cache - avoid hammering tmdb on unknown ids
                    cache.Set(ckMapping, string.Empty, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                }
            }

            return string.IsNullOrWhiteSpace(imdbId) ? null : imdbId;
        }
    }
}