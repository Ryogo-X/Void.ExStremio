using System.Text;
using System.Text.RegularExpressions;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Services {
    // Detects hls/dash playlists and rewrites their variant/segment uris
    // so every fetch goes back through /stream/proxy.
    public class PlaylistRewriter {
        // the query string belongs to the uri - cdns sign variants/segments with it, so it has to
        // travel inside the base64 (leftover text after the proxy url would be dropped by the route).
        // the last alternative catches extension-less root-relative variant uris (vk okcdn masters
        // carry /expires/.../video/ lines the extension alternatives can't latch onto)
        const string PlaylistUriRegex = "(?<uri>([^\"\n]*(.m3u8|.ts|.m4s)(\\?[^\\s\"\n]*)?|http://[^\n\"]*|https://[^\n\"]*|/(?![^\n\"]*#)[^\\s\"'\n]+))";

        readonly IHttpClientFactory httpClientFactory;
        readonly IServiceProvider serviceProvider;

        public PlaylistRewriter(IHttpClientFactory httpClientFactory, IServiceProvider serviceProvider) {
            this.httpClientFactory = httpClientFactory;
            this.serviceProvider = serviceProvider;
        }

        public async Task<bool> IsPlaylistAsync(string uriString, CancellationToken cancellationToken = default) {
            if (uriString.EndsWith(".ts") || uriString.EndsWith(".m4s")) { return false; }
            if (uriString.EndsWith(".m3u8")) { return true; }

            // unknown extension - probe the resolved url
            var client = httpClientFactory.CreateClient("proxy");
            using var headResponse = await client.GetAsync(uriString, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var resolvedUri = headResponse.RequestMessage!.RequestUri!.OriginalString;
            if (resolvedUri.EndsWith(".ts")) { return false; }
            if (resolvedUri.EndsWith(".m3u8")) { return true; }

            // the cdn edges spell the mpegurl media types differently (vk okcdn answers
            // "application/x-mpegURL") - compare case-insensitively
            var mediaType = headResponse.Content.Headers.ContentType?.MediaType;
            return string.Equals(mediaType, "application/vnd.apple.mpegurl", StringComparison.OrdinalIgnoreCase)
                || string.Equals(mediaType, "application/x-mpegurl", StringComparison.OrdinalIgnoreCase);
        }

        public async Task<(byte[] Content, string ContentType, int StatusCode)> FetchRewrittenAsync(HttpRequest request, string uriString, CancellationToken cancellationToken = default) {
            var client = httpClientFactory.CreateClient("proxy");
            using var response = await client.GetAsync(uriString, cancellationToken);
            var playlist = await response.Content.ReadAsStringAsync(cancellationToken);

            // only a successful response is a playlist worth rewriting - an error page (404/500)
            // is passed through as-is and the controller forwards its status
            if (response.IsSuccessStatusCode) {
                var matches = Regex.Matches(playlist, PlaylistUriRegex);
                if (matches.Count > 0) {
                    // relative uris are resolved against the playlist uri by the provider that knows the cdn
                    var proxifiedProvider = serviceProvider.GetServices<IMediaProvider>()
                        .OfType<IProxifiedMediaProvider>()
                        .FirstOrDefault(x => x.CanHandleUri(uriString));

                    foreach (Match match in matches) {
                        var rawUri = match.Groups["uri"].Value.Trim();
                        var cdnUri = rawUri;
                        if (!cdnUri.StartsWith("http")) {
                            if (proxifiedProvider != null) {
                                cdnUri = proxifiedProvider.ToAbsoluteUri(uriString, cdnUri);
                            } else {
                                cdnUri = new Uri(new Uri(uriString), cdnUri).ToString();
                            }
                        }

                        var url = UrlBuilder.AbsoluteUrl(request, "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(cdnUri))).ToString();
                        playlist = playlist.Replace(rawUri, url);
                    }
                }
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType;
            if (response.IsSuccessStatusCode && (string.IsNullOrEmpty(mediaType) || !mediaType.Contains(".mpegurl"))) {
                mediaType = "application/vnd.apple.mpegurl";
            }
            // an error page without a content type falls back like the non-playlist proxy path
            mediaType ??= "application/octet-stream";

            return (Encoding.UTF8.GetBytes(playlist), mediaType, (int)response.StatusCode);
        }
    }
}