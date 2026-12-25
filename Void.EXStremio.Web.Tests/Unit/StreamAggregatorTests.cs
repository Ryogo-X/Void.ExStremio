using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    // Regression: providers cache the MediaStream[] they return. Finalize replaces Url/BehaviorHints
    // in place, so the aggregator must work on clones - otherwise the cached instance keeps the first
    // request's absolute url and later requests from another host serve a stale one.
    public class StreamAggregatorTests {
        const string RelativeUrl = "/stream/play/abc?source=fake&format=HLS&quality=1080";

        class StubMediaProvider : IMediaProvider {
            readonly MediaStream[] streams;
            // the exact instance the provider handed out (what its cache holds)
            public MediaStream[] LastReturned { get; private set; } = [];

            public StubMediaProvider(MediaStream[] streams) {
                this.streams = streams;
            }

            public string ServiceName => "Fake";
            public bool CanGetStreams(string id) => true;
            public bool CanGetMedia(MediaLink link) => false;
            public Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
                LastReturned = streams;
                return Task.FromResult(streams);
            }
            public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        static StreamAggregator CreateAggregator(params IMediaProvider[] providers) {
            var services = new ServiceCollection();
            foreach (var provider in providers) {
                services.AddSingleton<IMediaProvider>(provider);
            }
            var serviceProvider = services.BuildServiceProvider();
            return new StreamAggregator(serviceProvider, new ProviderCircuitBreaker(), NullLogger<StreamAggregator>.Instance);
        }

        static HttpRequest Request(string host) {
            var context = new DefaultHttpContext();
            context.Request.Scheme = "http";
            context.Request.Host = new HostString(host);
            return context.Request;
        }

        static MediaStream Stream() => new MediaStream {
            CdnName = "fake",
            ProviderName = "Fake",
            Name = "[Fake]\n[1080p]",
            Title = "Inception",
            Quality = 1080,
            Url = RelativeUrl
        };

        [Fact]
        public async Task GetStreams_AbsolutizesAgainstEachRequestsHost_NotTheFirst() {
            var provider = new StubMediaProvider([Stream()]);
            var aggregator = CreateAggregator(provider);

            var first = await aggregator.GetStreamsAsync(Request("first.local"), ["tt1375666"], null, null, null);
            var second = await aggregator.GetStreamsAsync(Request("second.local"), ["tt1375666"], null, null, null);

            Assert.StartsWith("http://first.local/", first[0].Url);
            Assert.StartsWith("http://second.local/", second[0].Url);
        }

        [Fact]
        public async Task GetStreams_DoesNotMutateTheProvidersCachedInstance() {
            var cached = Stream();
            var provider = new StubMediaProvider([cached]);
            var aggregator = CreateAggregator(provider);

            await aggregator.GetStreamsAsync(Request("first.local"), ["tt1375666"], null, null, null);

            // the instance the provider cache holds keeps its relative url and no behavior hints
            Assert.Same(cached, provider.LastReturned[0]);
            Assert.Equal(RelativeUrl, cached.Url);
            Assert.Null(cached.BehaviorHints);
        }

        [Fact]
        public async Task GetStreams_CloneCarriesOverAllStreamData() {
            var provider = new StubMediaProvider([Stream()]);
            var aggregator = CreateAggregator(provider);

            var streams = await aggregator.GetStreamsAsync(Request("first.local"), ["tt1375666"], null, null, null);

            var stream = Assert.Single(streams);
            Assert.Equal("fake", stream.CdnName);
            Assert.Equal("Fake", stream.ProviderName);
            Assert.Equal("[Fake]\n[1080p]", stream.Name);
            Assert.Equal("Inception", stream.Title);
            Assert.Equal(1080, stream.Quality);
            Assert.Equal("exstremio | fake | 1080 | ", stream.BehaviorHints!.BingeGroup);
        }
    }
}