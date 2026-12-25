using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: the base-meta fallback chain in MetaEnricher.GetBaseMetaAsync -
    // provider order, circuit breaker skips and the negative-cache path.
    public class MetaEnricherTests {
        class StubMetaProvider : IMetadataProvider {
            readonly Func<string, string, Task<ExtendedMeta?>> handler;
            public int CallCount;

            public StubMetaProvider(Func<string, string, Task<ExtendedMeta?>> handler) {
                this.handler = handler;
            }

            public Task<ExtendedMeta?> GetMetadataAsync(string type, string id, CancellationToken cancellationToken = default) {
                CallCount++;
                return handler(type, id);
            }
        }

        static MetaEnricher CreateEnricher(ProviderCircuitBreaker? circuitBreaker, params IMetadataProvider[] providers) {
            var services = new ServiceCollection();
            services.AddLogging();
            foreach (var provider in providers) {
                services.AddSingleton<IMetadataProvider>(provider);
            }
            var serviceProvider = services.BuildServiceProvider();
            var cache = new MemoryCache(new MemoryCacheOptions());
            return new MetaEnricher(serviceProvider, cache, circuitBreaker ?? new ProviderCircuitBreaker(), NullLogger<MetaEnricher>.Instance);
        }

        [Fact]
        public async Task GetBaseMetaAsync_ProviderReturnsMeta_CachesAndServesFromCache() {
            var meta = new ExtendedMeta { Name = "Inception" };
            var provider = new StubMetaProvider((type, id) => Task.FromResult<ExtendedMeta?>(meta));
            var enricher = CreateEnricher(null, provider);

            var first = await enricher.GetBaseMetaAsync("movie", "tt1375666");
            var second = await enricher.GetBaseMetaAsync("movie", "tt1375666");

            Assert.Same(meta, first);
            Assert.Same(meta, second);
            Assert.Equal(1, provider.CallCount);
        }

        [Fact]
        public async Task GetBaseMetaAsync_FirstProviderThrows_FallsBackToSecond() {
            var meta = new ExtendedMeta { Name = "Inception" };
            var enricher = CreateEnricher(null,
                new StubMetaProvider((type, id) => throw new InvalidOperationException("cinemeta down")),
                new StubMetaProvider((type, id) => Task.FromResult<ExtendedMeta?>(meta)));

            var result = await enricher.GetBaseMetaAsync("movie", "tt1375666");

            Assert.Same(meta, result);
        }

        [Fact]
        public async Task GetBaseMetaAsync_CircuitOpen_SkipsProvider() {
            var provider = new StubMetaProvider((type, id) => Task.FromResult<ExtendedMeta?>(new ExtendedMeta { Name = "Inception" }));
            var circuitBreaker = new ProviderCircuitBreaker();
            for (var i = 0; i < 3; i++) { circuitBreaker.RecordFailure(provider.GetType().Name); }
            var enricher = CreateEnricher(circuitBreaker, provider);

            var result = await enricher.GetBaseMetaAsync("movie", "tt1375666");

            Assert.Equal(0, provider.CallCount);
            // the negative-cache path returns an empty meta, not null
            Assert.NotNull(result);
            Assert.Null(result.Name);
        }

        [Fact]
        public async Task GetBaseMetaAsync_AllProvidersFail_ReturnsEmptyMeta() {
            var enricher = CreateEnricher(null,
                new StubMetaProvider((type, id) => throw new InvalidOperationException("down")),
                new StubMetaProvider((type, id) => Task.FromResult<ExtendedMeta?>(null)));

            var result = await enricher.GetBaseMetaAsync("movie", "tt1375666");

            Assert.NotNull(result);
            Assert.Null(result.Name);
        }
    }
}