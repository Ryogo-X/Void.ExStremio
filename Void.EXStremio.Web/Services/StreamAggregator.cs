using System.Text.RegularExpressions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Services {
    // Fans stream requests out to all media providers, then dedupes, filters,
    // absolutizes and sorts the results.
    public class StreamAggregator {
        readonly IServiceProvider serviceProvider;
        readonly ILogger<StreamAggregator> logger;

        public StreamAggregator(IServiceProvider serviceProvider, ILogger<StreamAggregator> logger) {
            this.serviceProvider = serviceProvider;
            this.logger = logger;
        }

        public async Task<List<MediaStream>> GetStreamsAsync(HttpRequest request, IReadOnlyList<string> ids, int? season, int? episode, ExtendedMeta meta) {
            var uninitialized = serviceProvider.GetServices<IMediaProvider>()
                .Where(x => x is IInitializableProvider)
                .Select(x => (IInitializableProvider)x)
                .Where(x => !x.IsInitialized);
            await Parallel.ForEachAsync(uninitialized, async (x, _) => {
                try {
                    await x.Initialize();
                } catch (Exception ex) {
                    logger.LogError(ex, $"Failed to initialize provider {x.GetType().Name}");
                }
            });

            var streams = new List<MediaStream>();
            var streamProviders = serviceProvider.GetServices<IMediaProvider>();
            await Parallel.ForEachAsync(streamProviders, async (streamProvider, token) => {
                if (streamProvider is IInitializableProvider initializableProvider && !initializableProvider.IsReady) { return; }

                foreach (var id in ids) {
                    if (!streamProvider.CanGetStreams(id)) { continue; }

                    try {
                        var newStreams = await streamProvider.GetStreams(id, season, episode, meta);
                        if (!newStreams.Any()) { continue; }

                        lock (streams) {
                            foreach (var newStream in newStreams) {
                                var stream = streams.FirstOrDefault(x => x.CdnName == newStream.CdnName && x.Name == newStream.Name && x.Title == newStream.Title);
                                if (stream != null) { continue; }

                                streams.Add(newStream);
                            }
                        }

                        break;
                    } catch (Exception ex) {
                        logger.LogError(ex, $"{streamProvider.GetType().Name} error retrieving streams for id: {id}.\n{ex}");
                    }
                }
            });

            return Finalize(request, streams);
        }

        static List<MediaStream> Finalize(HttpRequest request, List<MediaStream> streams) {
            // drop sub-hd streams when hd ones exist
            var hasHdStreams = streams.Any(stream => {
                var qualityString = Regex.Match(stream.Name, "(?<quality>[0-9]+)p").Groups["quality"].Value;
                if (!int.TryParse(qualityString, out var quality)) { return true; }

                return quality > 640;
            });
            if (hasHdStreams) {
                streams.RemoveAll(stream => {
                    var qualityString = Regex.Match(stream.Name, "(?<quality>[0-9]+)p").Groups["quality"].Value;
                    if (!int.TryParse(qualityString, out var quality)) { return false; }

                    return quality < 640;
                });
            }

            // keep one provider per cdn
            var streamGroups = streams.GroupBy(x => x.CdnName).Where(x => !string.IsNullOrWhiteSpace(x.Key));
            foreach (var streamGroup in streamGroups) {
                var providerNames = streamGroup.Select(x => x.ProviderName).Distinct();
                foreach (var providerName in providerNames.Skip(1)) {
                    streams.RemoveAll(stream => stream.CdnName == streamGroup.Key && stream.ProviderName == providerName);
                }
            }

            // absolutize relative urls
            foreach (var stream in streams) {
                if (stream.Url.StartsWith("http")) { continue; }

                stream.Url = UrlBuilder.AbsoluteUrl(request, stream.Url).ToString();
            }

            // binge groups
            foreach (var stream in streams) {
                stream.BehaviorHints = new BehaviorHints() {
                    BingeGroup = $"exstremio | {stream.GetCdnSource()} | {stream.GetQuality()} | {stream.GetTranslation()}"
                };
            }

            streams.Sort((x, y) => {
                if (x.CdnName != y.CdnName) {
                    var names = new[] { x.CdnName, y.CdnName };
                    names.Sort(StringComparer.InvariantCultureIgnoreCase);

                    return names[0] == x.CdnName ? -1 : 1;
                }

                var xQuality = x.GetQuality();
                var yQuality = y.GetQuality();
                if (xQuality == yQuality) { return 0; }

                return xQuality > yQuality ? -1 : 1;
            });

            return streams;
        }
    }
}