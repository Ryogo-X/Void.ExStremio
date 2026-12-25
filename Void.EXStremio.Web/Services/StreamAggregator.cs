using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Services {
    // Fans stream requests out to all media providers, then dedupes, filters,
    // absolutizes and sorts the results.
    public class StreamAggregator {
        readonly IServiceProvider serviceProvider;
        readonly ProviderCircuitBreaker circuitBreaker;
        readonly ILogger<StreamAggregator> logger;

        public StreamAggregator(IServiceProvider serviceProvider, ProviderCircuitBreaker circuitBreaker, ILogger<StreamAggregator> logger) {
            this.serviceProvider = serviceProvider;
            this.circuitBreaker = circuitBreaker;
            this.logger = logger;
        }

        public async Task<List<MediaStream>> GetStreamsAsync(HttpRequest request, IReadOnlyList<string> ids, int? season, int? episode, ExtendedMeta? meta, CancellationToken cancellationToken = default) {
            var streams = new List<MediaStream>();
            var streamProviders = serviceProvider.GetServices<IMediaProvider>();
            await Parallel.ForEachAsync(streamProviders, cancellationToken, async (streamProvider, token) => {
                var providerName = streamProvider.GetType().Name;
                if (!circuitBreaker.IsAvailable(providerName)) {
                    logger.LogDebug("{ProviderName} circuit open - skipping", providerName);
                    return;
                }

                foreach (var id in ids) {
                    if (!streamProvider.CanGetStreams(id)) { continue; }

                    try {
                        var newStreams = await streamProvider.GetStreams(id, season, episode, meta, token);
                        circuitBreaker.RecordSuccess(providerName);
                        if (!newStreams.Any()) { continue; }

                        lock (streams) {
                            foreach (var newStream in newStreams) {
                                var stream = streams.FirstOrDefault(x => x.CdnName == newStream.CdnName && x.Name == newStream.Name && x.Title == newStream.Title);
                                if (stream != null) { continue; }

                                // clone: providers cache the arrays they return, and Finalize mutates
                                // Url/BehaviorHints in place - the cached originals must keep their
                                // relative urls so every host absolutizes against its own request
                                streams.Add(newStream.Clone());
                            }
                        }

                        break;
                    } catch (Exception ex) {
                        circuitBreaker.RecordFailure(providerName);
                        logger.LogError(ex, $"{providerName} error retrieving streams for id: {id}.\n{ex}");
                    }
                }
            });

            return Finalize(request, streams);
        }

        // request is only used to absolutize relative urls - tests with absolute urls pass null
        internal static List<MediaStream> Finalize(HttpRequest? request, List<MediaStream> streams) {
            // drop sub-hd streams when hd ones exist (quality 0 = unknown, always kept)
            var hasHdStreams = streams.Any(stream => stream.Quality == 0 || stream.Quality > 640);
            if (hasHdStreams) {
                streams.RemoveAll(stream => stream.Quality != 0 && stream.Quality < 640);
            }

            // keep one provider per cdn - deterministic: the alphabetically first provider name
            // wins, independent of the Parallel.ForEachAsync completion order that built the list
            var streamGroups = streams.GroupBy(x => x.CdnName).Where(x => !string.IsNullOrWhiteSpace(x.Key));
            foreach (var streamGroup in streamGroups) {
                var providerNames = streamGroup.Select(x => x.ProviderName).Distinct().OrderBy(x => x, StringComparer.OrdinalIgnoreCase);
                foreach (var providerName in providerNames.Skip(1)) {
                    streams.RemoveAll(stream => stream.CdnName == streamGroup.Key && stream.ProviderName == providerName);
                }
            }

            // absolutize relative urls
            foreach (var stream in streams) {
                if (string.IsNullOrEmpty(stream.Url) || stream.Url.StartsWith("http")) { continue; }

                stream.Url = UrlBuilder.AbsoluteUrl(request!, stream.Url).ToString();
            }

            // binge groups
            foreach (var stream in streams) {
                stream.BehaviorHints = new BehaviorHints() {
                    BingeGroup = $"exstremio | {stream.CdnName} | {stream.Quality} | {stream.Translation}"
                };
            }

            streams.Sort((x, y) => {
                if (x.CdnName != y.CdnName) {
                    var names = new[] { x.CdnName, y.CdnName };
                    names.Sort(StringComparer.InvariantCultureIgnoreCase);

                    return names[0] == x.CdnName ? -1 : 1;
                }

                if (x.Quality != y.Quality) {
                    return x.Quality > y.Quality ? -1 : 1;
                }

                // total order: List.Sort is unstable, so equal-ranked streams need deterministic
                // tie-breakers or their order flips between requests
                var byName = StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name);
                if (byName != 0) { return byName; }
                var byTitle = StringComparer.OrdinalIgnoreCase.Compare(x.Title, y.Title);
                if (byTitle != 0) { return byTitle; }
                return StringComparer.OrdinalIgnoreCase.Compare(x.Url, y.Url);
            });

            return streams;
        }
    }
}