using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Services;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: the cache must be bounded. SizeLimit only evicts when entries carry a
    // size, so these tests pin the entry-option pattern every cache.Set call site uses.
    public class CacheTtlTests {
        static MemoryCacheEntryOptions Entry(TimeSpan ttl) {
            return new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = ttl };
        }

        [Fact]
        public async Task MemoryCache_OverSizeLimit_EvictsLeastRecentlyUsed() {
            // mirrors production: a size limit with the default 5% compaction percentage
            // (the production limit is 5000; 100 keeps the test fast)
            var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 100 });

            for (var i = 0; i < 101; i++) {
                cache.Set($"entry-{i}", i, Entry(CacheTtl.Meta));
            }
            // entry-100 exceeded the limit and was rejected; the over-capacity compaction
            // evicts least recently used entries down to the 95% watermark (95 entries)

            // poll the entry count (TryGetValue would touch LastAccessed and skew the LRU order)
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
            while (cache.Count > 95 && DateTime.UtcNow < deadline) {
                await Task.Delay(10);
            }

            Assert.True(cache.Count <= 95);
            Assert.False(cache.TryGetValue<int>("entry-0", out _)); // oldest evicted
            Assert.True(cache.TryGetValue<int>("entry-99", out _)); // newest kept
        }

        [Fact]
        public void MemoryCache_UnderSizeLimit_KeepsEverything() {
            var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 10 });

            cache.Set("a", 1, Entry(CacheTtl.Meta));
            cache.Set("b", 2, Entry(CacheTtl.Meta));

            Assert.True(cache.TryGetValue<int>("a", out _));
            Assert.True(cache.TryGetValue<int>("b", out _));
        }

        [Fact]
        public void CacheTtl_Durations_MatchDocumentedLifetimes() {
            Assert.Equal(TimeSpan.FromMinutes(1), CacheTtl.Negative);
            Assert.Equal(TimeSpan.FromMinutes(2), CacheTtl.Edge);
            Assert.Equal(TimeSpan.FromHours(1), CacheTtl.Stream);
            Assert.Equal(TimeSpan.FromHours(12), CacheTtl.Meta);
            Assert.Equal(TimeSpan.FromHours(4), CacheTtl.Search);
            Assert.Equal(TimeSpan.FromHours(24), CacheTtl.Id);
        }
    }
}