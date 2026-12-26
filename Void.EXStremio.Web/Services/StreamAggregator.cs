using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Services {
    // Fans stream requests out to all media providers, then dedupes, filters,
    // absolutizes and sorts the results.
    public class StreamAggregator {
        readonly IServiceProvider serviceProvider;
        readonly ProviderCircuitBreaker circuitBreaker;
        readonly IMemoryCache cache;
        readonly ILogger<StreamAggregator> logger;

        public StreamAggregator(IServiceProvider serviceProvider, ProviderCircuitBreaker circuitBreaker, IMemoryCache cache, ILogger<StreamAggregator> logger) {
            this.serviceProvider = serviceProvider;
            this.circuitBreaker = circuitBreaker;
            this.cache = cache;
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

            await FilterUnresolvableHostsAsync(streams, cancellationToken);
            return Finalize(request, streams);
        }

        // cdn hosts die (nxdomain) and a dead provider sorts first alphabetically, so the
        // player auto-plays a dead url into a 502. drop streams whose underlying host does
        // not resolve; the verdict is cached, costing one dns lookup per host per ttl.
        async Task FilterUnresolvableHostsAsync(List<MediaStream> streams, CancellationToken cancellationToken) {
            var hosts = new List<string>();
            foreach (var stream in streams) {
                var host = GetUnderlyingHost(stream.Url);
                if (host != null && !hosts.Contains(host)) { hosts.Add(host); }
            }
            if (hosts.Count == 0) { return; }

            var alive = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            await Parallel.ForEachAsync(hosts, cancellationToken, async (host, token) => {
                alive[host] = await IsHostAliveAsync(host, token);
            });

            for (var i = streams.Count - 1; i >= 0; i--) {
                var host = GetUnderlyingHost(streams[i].Url);
                if (host != null && !alive[host]) { streams.RemoveAt(i); }
            }
        }

        // the host a stream url ultimately points at: absolute urls as-is, proxied urls
        // (/stream/proxy/<b64>, /stream/play/<b64>) decoded back to their origin
        static string? GetUnderlyingHost(string? url) {
            if (string.IsNullOrEmpty(url)) { return null; }

            var target = url;
            foreach (var prefix in new[] { "/stream/proxy/", "/stream/play/" }) {
                if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
                    try {
                        var encoded = url.Substring(prefix.Length);
                        var slash = encoded.IndexOf('?');
                        if (slash >= 0) { encoded = encoded.Substring(0, slash); }
                        target = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(encoded)));
                    } catch (FormatException) {
                        return null;
                    }
                    break;
                }
            }

            return Uri.TryCreate(target, UriKind.Absolute, out var uri) ? uri.Host : null;
        }

        async Task<bool> IsHostAliveAsync(string host, CancellationToken cancellationToken) {
            var ckHost = "HOST:[host]".Replace("[host]", host);
            if (cache.TryGetValue<bool>(ckHost, out var cached)) { return cached; }

            bool alive;
            try {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));
                await Dns.GetHostAddressesAsync(host, timeout.Token);
                alive = true;
            } catch (Exception ex) when (ex is SocketException or OperationCanceledException) {
                alive = false;
            }

            cache.Set(ckHost, alive, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Host });
            return alive;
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