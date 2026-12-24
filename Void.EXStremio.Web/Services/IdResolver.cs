using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;

namespace Void.EXStremio.Web.Services {
    // Resolves alternate ids (kinopoisk, provider-specific custom ids) for a source id
    // and caches the results, including negative entries for failed lookups.
    public class IdResolver {
        readonly IServiceProvider serviceProvider;
        readonly IMemoryCache cache;
        readonly ILogger<IdResolver> logger;

        readonly string CACHE_KEY_ID_MAPPING;
        readonly string CACHE_KEY_CUSTOM_IDS;

        public IdResolver(IServiceProvider serviceProvider, IMemoryCache cache, ILogger<IdResolver> logger) {
            this.serviceProvider = serviceProvider;
            this.cache = cache;
            this.logger = logger;

            CACHE_KEY_ID_MAPPING = "MAPPINGS:[type]:[id]";
            CACHE_KEY_CUSTOM_IDS = "CUSTOM:[provider]:[id]";
        }

        public async Task<string?> GetKinopoiskIdAsync(string imdbId) {
            var ckMapping = CACHE_KEY_ID_MAPPING
                .Replace("[type]", "imdb")
                .Replace("[id]", imdbId);
            string? kpId = null;
            if (!cache.TryGetValue<string>(ckMapping, out kpId)) {
                var providers = serviceProvider.GetServices<IKinopoiskIdProvider>();
                foreach (var provider in providers) {
                    try {
                        kpId = await provider.GetKinopoiskIdAsync(imdbId);
                    } catch (Exception ex) {
                        logger.LogError($"{provider.GetType().Name} error retrieving KP id.\n{ex}");
                    }

                    if (!string.IsNullOrWhiteSpace(kpId)) { break; }
                }

                if (!string.IsNullOrWhiteSpace(kpId)) {
                    cache.Set(ckMapping, kpId, TimeSpan.FromHours(24));
                } else {
                    // negative cache - avoid hammering id providers on repeated failures
                    kpId = string.Empty;
                    cache.Set(ckMapping, kpId, TimeSpan.FromMinutes(1));
                    logger.LogWarning($"Not able to retrieve KP id for (id: {imdbId})");
                }
            }

            return string.IsNullOrWhiteSpace(kpId) ? null : kpId;
        }

        public async Task<IReadOnlyList<string>> GetCustomIdsAsync(string imdbId, ExtendedMeta meta) {
            var ids = new List<string>();
            var providers = serviceProvider.GetServices<ICustomIdProvider>();
            await Parallel.ForEachAsync(providers, async (provider, token) => {
                var ckCustom = CACHE_KEY_CUSTOM_IDS
                    .Replace("[provider]", provider.GetType().Name)
                    .Replace("[id]", imdbId);
                var customIds = cache.TryGetValue<CustomIdResult[]>(ckCustom, out var cached) ? cached : null;
                if (customIds == null) {
                    try {
                        customIds = await provider.GetCustomIds(meta);
                    } catch (Exception ex) {
                        logger.LogError($"{provider.GetType().Name} error retrieving custom ids.\n{ex}");
                    }
                    customIds ??= [];

                    if (customIds.FirstOrDefault()?.Expiration.HasValue != true) {
                        cache.Set(ckCustom, customIds, DateTimeOffset.Now.AddHours(8));
                    } else {
                        cache.Set(ckCustom, customIds, customIds.First().Expiration.Value);
                    }
                }

                lock (ids) {
                    ids.AddRange(customIds.Select(x => x.Id));
                }
            });

            return ids;
        }
    }
}