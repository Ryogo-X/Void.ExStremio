using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;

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
    }
}