using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;

namespace Void.EXStremio.Web.Services {
    // Resolves and caches metadata for a source id: the base meta (cinemeta) plus
    // enrichment from all additional metadata providers.
    public class MetaEnricher {
        readonly IServiceProvider serviceProvider;
        readonly IMemoryCache cache;
        readonly ProviderCircuitBreaker circuitBreaker;
        readonly ILogger<MetaEnricher> logger;

        readonly string CACHE_KEY_BASE_META;
        readonly string CACHE_KEY_ENRICHED_META;

        public MetaEnricher(IServiceProvider serviceProvider, IMemoryCache cache, ProviderCircuitBreaker circuitBreaker, ILogger<MetaEnricher> logger) {
            this.serviceProvider = serviceProvider;
            this.cache = cache;
            this.circuitBreaker = circuitBreaker;
            this.logger = logger;

            CACHE_KEY_BASE_META = "META:IMDB:[imdb]";
            CACHE_KEY_ENRICHED_META = "META:IMDB:EXT:[imdb]";
        }

        public async Task<ExtendedMeta?> GetBaseMetaAsync(string type, string imdbId, CancellationToken cancellationToken = default) {
            var ckMeta = CACHE_KEY_BASE_META.Replace("[imdb]", imdbId);
            if (!cache.TryGetValue<ExtendedMeta>(ckMeta, out var cachedMeta)) {
                var metaProvider = serviceProvider.GetService<IMetadataProvider>();
                cachedMeta = await metaProvider.GetMetadataAsync(type, imdbId, cancellationToken);

                if (cachedMeta != null) {
                    cache.Set(ckMeta, cachedMeta, TimeSpan.FromHours(12));
                } else {
                    // negative cache - avoid hammering cinemeta on repeated failures
                    cachedMeta = new ExtendedMeta();
                    cache.Set(ckMeta, cachedMeta, TimeSpan.FromMinutes(1));
                    logger.LogError($"Cannot retrieve metadata for (id: {imdbId}, type: {type})");
                }
            }

            return cachedMeta;
        }

        public async Task<ExtendedMeta?> GetEnrichedMetaAsync(string type, string imdbId, IReadOnlyList<string> ids, CancellationToken cancellationToken = default) {
            var ckMetaExt = CACHE_KEY_ENRICHED_META.Replace("[imdb]", imdbId);
            if (cache.TryGetValue<ExtendedMeta>(ckMetaExt, out var cachedMeta)) {
                return cachedMeta;
            }

            var meta = await GetBaseMetaAsync(type, imdbId, cancellationToken);
            if (meta == null) { return null; }

            var providers = serviceProvider.GetServices<IAdditionalMetadataProvider>();
            await Parallel.ForEachAsync(providers, cancellationToken, async (provider, token) => {
                var providerName = provider.GetType().Name;
                if (!circuitBreaker.IsAvailable(providerName)) {
                    logger.LogDebug("{ProviderName} circuit open - skipping enrichment", providerName);
                    return;
                }

                foreach (var id in ids) {
                    try {
                        if (!provider.CanGetAdditionalMetadata(id)) { continue; }

                        var extMeta = await provider.GetAdditionalMetadataAsync(type, id, token);
                        circuitBreaker.RecordSuccess(providerName);
                        if (extMeta == null) { continue; }

                        lock (meta) {
                            meta.Extend(extMeta);
                        }
                    } catch (Exception ex) {
                        circuitBreaker.RecordFailure(providerName);
                        logger.LogError($"{providerName} error retrieving extended meta for id: {id}.\n{ex}");
                    }
                }
            });

            if (string.IsNullOrWhiteSpace(meta.Name)) {
                // don't cache substanceless meta - the next request retries enrichment
                return null;
            }

            cache.Set(ckMetaExt, meta, TimeSpan.FromHours(12));
            return meta;
        }
    }
}