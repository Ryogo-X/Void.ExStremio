using System.Threading;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // IdResolver caches imdb->kp mappings and negative entries, skips providers whose circuit is
    // open, and walks a fallback chain until one yields an id.
    public class IdResolverTests {
        class CountingKpProvider : IKinopoiskIdProvider {
            public int Calls;
            readonly Func<string, string?> factory;
            public CountingKpProvider(Func<string, string?> factory) { this.factory = factory; }
            public Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default) {
                Interlocked.Increment(ref Calls);
                return Task.FromResult(factory(imdbId));
            }
        }

        static (IdResolver resolver, ProviderCircuitBreaker breaker) CreateResolver(ProviderCircuitBreaker breaker, params IKinopoiskIdProvider[] providers) {
            var services = new ServiceCollection();
            services.AddLogging();
            foreach (var provider in providers) {
                services.AddSingleton<IKinopoiskIdProvider>(provider);
            }
            var serviceProvider = services.BuildServiceProvider();
            return (new IdResolver(serviceProvider, new MemoryCache(new MemoryCacheOptions()), breaker, NullLogger<IdResolver>.Instance), breaker);
        }

        [Fact]
        public async Task GetKinopoiskId_Success_CachesAndSkipsProviderOnSecondCall() {
            var provider = new CountingKpProvider(_ => "kp123");
            var (resolver, _) = CreateResolver(new ProviderCircuitBreaker(), provider);

            var first = await resolver.GetKinopoiskIdAsync("tt0000001");
            var second = await resolver.GetKinopoiskIdAsync("tt0000001");

            Assert.Equal("kp123", first);
            Assert.Equal("kp123", second);
            Assert.Equal(1, provider.Calls); // served from cache the second time
        }

        [Fact]
        public async Task GetKinopoiskId_Failure_NegativeCachesAndSkipsProviderOnSecondCall() {
            var provider = new CountingKpProvider(_ => null);
            var (resolver, _) = CreateResolver(new ProviderCircuitBreaker(), provider);

            var first = await resolver.GetKinopoiskIdAsync("tt0000001");
            var second = await resolver.GetKinopoiskIdAsync("tt0000001");

            Assert.Null(first);
            Assert.Null(second);
            Assert.Equal(1, provider.Calls); // negative entry cached, provider not re-hit
        }

        [Fact]
        public async Task GetKinopoiskId_FallbackChain_StopsAtFirstSuccess() {
            var first = new CountingKpProvider(_ => null);
            var second = new CountingKpProvider(_ => "kp2");
            var (resolver, _) = CreateResolver(new ProviderCircuitBreaker(), first, second);

            var result = await resolver.GetKinopoiskIdAsync("tt0000001");

            Assert.Equal("kp2", result);
            Assert.Equal(1, first.Calls);
            Assert.Equal(1, second.Calls);
        }

        [Fact]
        public async Task GetKinopoiskId_CircuitOpen_SkipsProviderEntirely() {
            var provider = new CountingKpProvider(_ => "kp123");
            var breaker = new ProviderCircuitBreaker();
            for (var i = 0; i < 3; i++) { breaker.RecordFailure(nameof(CountingKpProvider)); }
            var (resolver, _) = CreateResolver(breaker, provider);

            var result = await resolver.GetKinopoiskIdAsync("tt0000001");

            Assert.Null(result);
            Assert.Equal(0, provider.Calls); // open circuit - provider never consulted
        }

        [Fact]
        public async Task GetKinopoiskId_CachesPerId() {
            var provider = new CountingKpProvider(id => "kp-" + id);
            var (resolver, _) = CreateResolver(new ProviderCircuitBreaker(), provider);

            Assert.Equal("kp-tt1", await resolver.GetKinopoiskIdAsync("tt1"));
            Assert.Equal("kp-tt2", await resolver.GetKinopoiskIdAsync("tt2"));
            Assert.Equal("kp-tt1", await resolver.GetKinopoiskIdAsync("tt1")); // cached
            Assert.Equal(2, provider.Calls); // tt1 and tt2 each resolved once
        }
    }
}