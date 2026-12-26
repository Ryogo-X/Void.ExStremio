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
                // relative uris are resolved against the playlist uri by the provider that knows the cdn
                var proxifiedProvider = serviceProvider.GetServices<IMediaProvider>()
                    .OfType<IProxifiedMediaProvider>()
                    .FirstOrDefault(x => x.CanHandleUri(uriString));

                var matches = Regex.Matches(playlist, PlaylistUriRegex);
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

                // the provider may normalise the playlist itself (veoveo collapses its duplicated
                // per-quality audio groups and tags them with LANGUAGE)
                if (proxifiedProvider != null) {
                    var processed = proxifiedProvider.PostProcessPlaylist(playlist);
                    if (processed != null) { playlist = processed; }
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

        // cdn masters repeat the same audio rendition set once per mirror/failover group
        // (audio0 / failover-audio-0) or once per quality (audio1080 / audio720), and list the
        // same voice-over once per rendition (rus0..rus4 of one dub). players such as stremio
        // flatten every ext-x-media entry into one list, so each track shows up once per group
        // and once per rendition. keep the first group, the first variant per resolution and the
        // first track per language, and tag surviving tracks with a language parsed from the
        // "(RUS)"/"(UKR)" suffix when the cdn doesn't spell LANGUAGE out.
        public static string? CollapseDuplicateAudioGroups(string playlist) {
            var lines = playlist.Replace("\r\n", "\n").Split('\n');

            var groupIds = new List<string>();
            foreach (var line in lines) {
                if (!line.StartsWith("#EXT-X-MEDIA:") || !line.Contains("TYPE=AUDIO")) { continue; }
                var gid = Regex.Match(line, "GROUP-ID=\"(?<g>[^\"]+)\"").Groups["g"].Value;
                if (gid.Length > 0 && !groupIds.Contains(gid)) { groupIds.Add(gid); }
            }
            if (groupIds.Count < 2) { return null; }

            var keep = groupIds[0];
            var langBySuffix = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) {
                ["RUS"] = "ru", ["UKR"] = "uk", ["ENG"] = "en", ["JAP"] = "ja", ["ITA"] = "it",
                ["GER"] = "de", ["FRE"] = "fr", ["SPA"] = "es", ["POL"] = "pl", ["CHN"] = "zh",
                ["KOR"] = "ko", ["TUR"] = "tr", ["BLR"] = "be", ["KAZ"] = "kk", ["CZE"] = "cs"
            };

            var result = new List<string>(lines.Length);
            var seenResolutions = new HashSet<string>();
            var seenLanguages = new HashSet<string>();
            var dropNextUri = false;
            foreach (var original in lines) {
                var line = original;
                if (dropNextUri && !line.StartsWith("#")) { dropNextUri = false; continue; }
                dropNextUri = false;

                if (line.StartsWith("#EXT-X-MEDIA:") && line.Contains("TYPE=AUDIO")) {
                    var gid = Regex.Match(line, "GROUP-ID=\"(?<g>[^\"]+)\"").Groups["g"].Value;
                    if (gid != keep) { continue; } // drop the duplicate per-mirror groups

                    if (!line.Contains("LANGUAGE=")) {
                        var name = Regex.Match(line, "NAME=\"(?<n>[^\"]*)\"").Groups["n"].Value;
                        var suffix = Regex.Match(name, "\\((?<l>[A-Za-z]{3})\\)\\s*$").Groups["l"].Value;
                        if (suffix.Length > 0 && langBySuffix.TryGetValue(suffix, out var lang)) {
                            line = Regex.Replace(line, "(GROUP-ID=\"[^\"]+\")", $"$1,LANGUAGE=\"{lang}\"");
                        }
                    }

                    // one rendition per language - the rest are the same voice-over re-encoded
                    var language = Regex.Match(line, "LANGUAGE=\"(?<l>[^\"]+)\"").Groups["l"].Value;
                    if (language.Length > 0 && !seenLanguages.Add(language)) { continue; }

                    result.Add(line);
                } else if (line.StartsWith("#EXT-X-STREAM-INF:")) {
                    line = Regex.Replace(line, "AUDIO=\"[^\"]+\"", $"AUDIO=\"{keep}\"");
                    var resolution = Regex.Match(line, "RESOLUTION=[0-9]+x[0-9]+").Value;
                    if (resolution.Length > 0 && !seenResolutions.Add(resolution)) {
                        dropNextUri = true; // the mirror variant duplicates a kept one
                        continue;
                    }
                    result.Add(line);
                } else {
                    result.Add(line);
                }
            }

            return string.Join("\n", result);
        }
    }
}