using System.Threading;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // MetaEnricher resolves base meta (fallback chain) and enrichment (parallel), caching both.
    // A failed base lookup is negative-cached as an empty meta; substanceless enriched meta is
    // not cached so the next request retries enrichment.
    public class MetaEnricherTests {
        class CountingMetaProvider : IMetadataProvider {
            public int Calls;
            readonly Func<string, ExtendedMeta?> factory;
            public CountingMetaProvider(Func<string, ExtendedMeta?> factory) { this.factory = factory; }
            public Task<ExtendedMeta?> GetMetadataAsync(string type, string id, CancellationToken cancellationToken = default) {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(factory(id));
            }
        }

        class CountingEnrichProvider : IAdditionalMetadataProvider {
            public int Calls;
            readonly Func<string, bool> canGet;
            readonly Func<string, ExtendedMeta?> factory;
            public CountingEnrichProvider(Func<string, bool> canGet, Func<string, ExtendedMeta?> factory) {
                this.canGet = canGet;
                this.factory = factory;
            }
            public bool CanGetAdditionalMetadata(string id) => canGet(id);
            public Task<ExtendedMeta?> GetAdditionalMetadataAsync(string type, string id, CancellationToken cancellationToken = default) {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(factory(id));
            }
        }

        static ExtendedMeta Meta(string? name, params string[] altTitles) {
            var meta = new ExtendedMeta { Name = name };
            foreach (var alt in altTitles) { meta.AlternativeTitles.Add(alt); }
            return meta;
        }

        static (MetaEnricher enricher, ProviderCircuitBreaker breaker) CreateEnricher(
            ProviderCircuitBreaker breaker,
            params object[] providers) {
            var services = new ServiceCollection();
            services.AddLogging();
            foreach (var provider in providers) {
                if (provider is IMetadataProvider meta) { services.AddSingleton(meta); }
                if (provider is IAdditionalMetadataProvider enrich) { services.AddSingleton(enrich); }
            }
            var serviceProvider = services.BuildServiceProvider();
            return (new MetaEnricher(serviceProvider, new MemoryCache(new MemoryCacheOptions()), breaker, NullLogger<MetaEnricher>.Instance), breaker);
        }

        [Fact]
        public async Task GetBaseMeta_Success_CachesAndSkipsProviderOnSecondCall() {
            var provider = new CountingMetaProvider(_ => Meta("Movie"));
            var (enricher, _) = CreateEnricher(new ProviderCircuitBreaker(), provider);

            var first = await enricher.GetBaseMetaAsync("movie", "tt1");
            var second = await enricher.GetBaseMetaAsync("movie", "tt1");

            Assert.Equal("Movie", first!.Name);
            Assert.Equal("Movie", second!.Name);
            Assert.Equal(1, provider.Calls);
        }

        [Fact]
        public async Task GetBaseMeta_AllProvidersNull_NegativeCachesEmptyMeta() {
            var provider = new CountingMetaProvider(_ => null);
            var (enricher, _) = CreateEnricher(new ProviderCircuitBreaker(), provider);

            var first = await enricher.GetBaseMetaAsync("movie", "tt1");
            var second = await enricher.GetBaseMetaAsync("movie", "tt1");

            // failure yields a non-null but substanceless meta, negative-cached
            Assert.NotNull(first);
            Assert.Null(first!.Name);
            Assert.NotNull(second);
            Assert.Equal(1, provider.Calls); // negative entry cached, provider not re-hit
        }

        [Fact]
        public async Task GetBaseMeta_FallbackChain_StopsAtFirstSuccess() {
            var first = new CountingMetaProvider(_ => null);
            var second = new CountingMetaProvider(_ => Meta("Found"));
            var (enricher, _) = CreateEnricher(new ProviderCircuitBreaker(), first, second);

            var result = await enricher.GetBaseMetaAsync("movie", "tt1");

            Assert.Equal("Found", result!.Name);
            Assert.Equal(1, first.Calls);
            Assert.Equal(1, second.Calls);
        }

        [Fact]
        public async Task GetEnrichedMeta_AppliesEnrichmentAndCaches() {
            var baseProvider = new CountingMetaProvider(_ => Meta("Movie", "Original Title"));
            var enrichProvider = new CountingEnrichProvider(_ => true, _ => Meta(null, "Alt From Enrichment"));
            var (enricher, _) = CreateEnricher(new ProviderCircuitBreaker(), baseProvider, enrichProvider);

            var result = await enricher.GetEnrichedMetaAsync("movie", "tt1", ["tt1"]);

            Assert.Equal("Movie", result!.Name);
            Assert.Contains("Alt From Enrichment", result.AlternativeTitles);
            // original alt titles survive enrichment
            Assert.Contains("Original Title", result.AlternativeTitles);

            // second call served from the enriched cache - enrichment not re-run
            var second = await enricher.GetEnrichedMetaAsync("movie", "tt1", ["tt1"]);
            Assert.Equal(1, enrichProvider.Calls);
            Assert.Equal(1, baseProvider.Calls);
            Assert.Same(result, second);
        }

        [Fact]
        public async Task GetEnrichedMeta_NoName_ReturnsNullAndDoesNotCache() {
            var baseProvider = new CountingMetaProvider(_ => Meta(null));
            // enrichment runs but contributes no name, so the meta stays substanceless
            var enrichProvider = new CountingEnrichProvider(_ => true, _ => Meta(null, "Alt"));
            var (enricher, _) = CreateEnricher(new ProviderCircuitBreaker(), baseProvider, enrichProvider);

            var first = await enricher.GetEnrichedMetaAsync("movie", "tt1", ["tt1"]);
            var second = await enricher.GetEnrichedMetaAsync("movie", "tt1", ["tt1"]);

            // substanceless meta is not cached, so enrichment is retried on the second call
            Assert.Null(first);
            Assert.Null(second);
            Assert.Equal(2, enrichProvider.Calls);
            Assert.Equal(1, baseProvider.Calls); // base meta is cached even when empty
        }

        [Fact]
        public async Task GetEnrichedMeta_CircuitOpen_SkipsEnrichmentButKeepsBaseMeta() {
            var baseProvider = new CountingMetaProvider(_ => Meta("Movie"));
            var enrichProvider = new CountingEnrichProvider(_ => true, _ => Meta(null, "Alt"));
            var breaker = new ProviderCircuitBreaker();
            for (var i = 0; i < 3; i++) { breaker.RecordFailure(nameof(CountingEnrichProvider)); }
            var (enricher, _) = CreateEnricher(breaker, baseProvider, enrichProvider);

            var result = await enricher.GetEnrichedMetaAsync("movie", "tt1", ["tt1"]);

            Assert.Equal("Movie", result!.Name);
            Assert.DoesNotContain("Alt", result.AlternativeTitles);
            Assert.Equal(0, enrichProvider.Calls); // open circuit - enrichment skipped
        }
    }
}