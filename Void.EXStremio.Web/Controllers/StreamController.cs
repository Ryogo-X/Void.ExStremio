using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Controllers {
    [ApiController]
    [Route("[controller]")]
    public class StreamController : Controller {
        readonly IHttpClientFactory httpClientFactory;
        readonly IdResolver idResolver;
        readonly MetaEnricher metaEnricher;
        readonly StreamAggregator streamAggregator;
        readonly PlaylistRewriter playlistRewriter;
        readonly ILogger<StreamController> logger;

        public StreamController(IHttpClientFactory httpClientFactory, IdResolver idResolver, MetaEnricher metaEnricher, StreamAggregator streamAggregator, PlaylistRewriter playlistRewriter, ILogger<StreamController> logger) {
            this.httpClientFactory = httpClientFactory;
            this.idResolver = idResolver;
            this.metaEnricher = metaEnricher;
            this.streamAggregator = streamAggregator;
            this.playlistRewriter = playlistRewriter;
            this.logger = logger;
        }

        // catalog ids drift: some titles are listed under an imdb id that cinemeta/tmdb meta
        // no longer know (the meta lookups come back empty and every provider then skips the
        // title). the aliases keep those titles resolvable under their canonical id.
        static readonly Dictionary<string, string> IdAliases = new(StringComparer.OrdinalIgnoreCase) {
            ["tt28663280"] = "tt22248376" // frieren - cinemeta meta is empty for the old id
        };

        // GET /stream/movie/tt0032138
        [HttpGet("/stream/{type}/{sourceId}")]
        public async Task<JsonResult> GetAsync(string type, string sourceId, CancellationToken cancellationToken) {
            var parts = sourceId.Replace(".json", "").Split(':');

            // tmdb catalog addons address ids as "tmdb:<num>" (optionally ":season:episode");
            // the media providers only speak imdb/kp, so map them back to the imdb id first
            string id;
            int? season = null;
            int? episode = null;
            if (parts.Length >= 2 && parts[0].Equals("tmdb", StringComparison.OrdinalIgnoreCase)) {
                id = "tmdb:" + parts[1];
                if (parts.Length >= 4 && int.TryParse(parts[2], out var tmdbSeason) && int.TryParse(parts[3], out var tmdbEpisode)) {
                    season = tmdbSeason;
                    episode = tmdbEpisode;
                }
            } else {
                id = parts[0];
                if (parts.Length > 2 && int.TryParse(parts[1], out var seasonNumber) && int.TryParse(parts[2], out var episodeNumber)) {
                    season = seasonNumber;
                    episode = episodeNumber;
                }
            }

            if (id.StartsWith("tmdb:")) {
                var imdbId = await idResolver.GetImdbIdFromTmdbAsync(id.Substring("tmdb:".Length), type, cancellationToken);
                if (!string.IsNullOrWhiteSpace(imdbId)) { id = imdbId; }
            }

            var ids = new List<string> { id };
            ExtendedMeta? meta = null;
            if (id.StartsWith("tt")) {
                if (IdAliases.TryGetValue(id, out var alias) && !ids.Contains(alias)) { ids.Add(alias); }

                var kpId = await idResolver.GetKinopoiskIdAsync(id, cancellationToken);
                if (!string.IsNullOrWhiteSpace(kpId)) { ids.Add(kpId); }

                meta = await metaEnricher.GetEnrichedMetaAsync(type, id, ids, cancellationToken);
                if (meta != null) {
                    meta.KpId = ids.FirstOrDefault(x => x.StartsWith("kp"));
                }
            }

            var streams = await streamAggregator.GetStreamsAsync(Request, ids, season, episode, meta, cancellationToken);
            return new JsonResult(new { streams });
        }

        [HttpGet("/stream/play/{encodedUrl}")]
        [HttpHead("/stream/play/{encodedUrl}")]
        public async Task<IActionResult> Play(string encodedUrl, [FromQuery]string source, [FromQuery]MediaFormatType format, [FromQuery]string quality, CancellationToken cancellationToken) {
            if (!TryDecodeUrl(encodedUrl, out var uriString) || !Uri.TryCreate(uriString, UriKind.Absolute, out var sourceUri)) {
                return BadRequest("Invalid encoded url.");
            }
            var mediaLink = new MediaLink(sourceUri, source, format, quality);

            var mediaProvider = HttpContext.RequestServices.GetServices<IMediaProvider>().FirstOrDefault(x => x.CanGetMedia(mediaLink));
            if (mediaProvider == null) {
                logger?.LogWarning($"No provider found to handle the request: (source: {source}, format: {format}, quality: {quality})");
                throw new InvalidDataException("No provider found to handle the request.");
            }

            var rangeHeader = ParseRangeHeader(Request);

            IMediaSource media;
            try {
                media = await mediaProvider.GetMedia(mediaLink, rangeHeader, cancellationToken);
            } catch (HttpRequestException ex) {
                // a dead/expired upstream (403/503/dns) is the cdn's failure, not ours - surface
                // it as 502 so the player can move on instead of an unhandled 500
                logger.LogWarning("Upstream fetch failed for {Uri}: {Message}", mediaLink.SourceUri, ex.Message);
                return StatusCode(StatusCodes.Status502BadGateway);
            }

            FileResult file;
            if (media is StreamMediaSource streamMedia) {
                // the provider already forwarded the request's Range header upstream and returns
                // exactly that slice (ContentRange/AcceptRanges describe it). MVC range processing
                // would re-apply the request range against the already-partial stream and 416 it,
                // so keep it off and rely on the headers set below
                file = File(streamMedia.Stream, streamMedia.ContentType, false);

                if (!string.IsNullOrWhiteSpace(streamMedia.AcceptRanges)) {
                    Response.Headers.Append("Accept-Ranges", streamMedia.AcceptRanges);
                }
                if (!string.IsNullOrWhiteSpace(streamMedia.ContentRange)) {
                    Response.Headers.Append("Content-Range", streamMedia.ContentRange);
                    Response.StatusCode = (int)HttpStatusCode.PartialContent;
                }
                // unknown upstream length (chunked) must stay header-less, not Content-Length: 0
                if (streamMedia.ContentLength.HasValue) {
                    Response.Headers.Append("Content-Length", streamMedia.ContentLength.Value.ToString());
                }
            } else if (media is PlaylistMediaSource playlistMedia) {
                file = File(playlistMedia.Content, playlistMedia.ContentType);
            } else {
                throw new InvalidDataException("Unknown media type.");
            }

            return file;
        }

        [HttpGet("/stream/proxy/{**encodedUrl}")]
        [HttpHead("/stream/proxy/{**encodedUrl}")]
        public async Task<IActionResult> Proxy(string encodedUrl, CancellationToken cancellationToken, [FromQuery]string? seg = null) {
            if (!TryDecodeUrl(encodedUrl, out var uriString) || !Uri.TryCreate(uriString, UriKind.Absolute, out _)) {
                return BadRequest("Invalid encoded url.");
            }

            // dash segment templates carry a literal $Number$ inside the proxied url; the client
            // substitutes the number into the ?seg= query, which travels with the base64 path
            if (!string.IsNullOrEmpty(seg)) {
                uriString = uriString.Replace("$Number$", seg);
            }

            try {
                return await ProxyCoreAsync(uriString, cancellationToken);
            } catch (HttpRequestException ex) {
                // dead cdn hosts (nxdomain) / expired tokens are upstream failures - a clean
                // 502 beats an unhandled 500 for the player
                logger.LogWarning("Proxy fetch failed for {Uri}: {Message}", uriString, ex.Message);
                return StatusCode(StatusCodes.Status502BadGateway);
            } catch (Exception ex) {
                // anything else (mpd rewrite regex, malformed content) must not die silently -
                // log the stack so the next 500 is diagnosable
                logger.LogError(ex, "Proxy failed for {Uri}", uriString);
                return StatusCode(StatusCodes.Status500InternalServerError);
            }
        }

        async Task<IActionResult> ProxyCoreAsync(string uriString, CancellationToken cancellationToken) {
            if (await playlistRewriter.IsPlaylistAsync(uriString, cancellationToken)) {
                var (content, contentType, statusCode) = await playlistRewriter.FetchRewrittenAsync(Request, uriString, cancellationToken);
                // forward the upstream status (404/500 etc.) instead of masking failures as 200
                Response.StatusCode = statusCode;
                return new FileContentResult(content, contentType);
            }

            // progressive mp4s served behind the proxy (veoveo's single-file streams, whose urls
            // end in a query string rather than .mp4) need range forwarding too, otherwise the
            // player cannot seek; playlists/segments ignore the header upstream anyway
            var rangeHeader = ParseRangeHeader(Request);

            var client = httpClientFactory.CreateClient("proxy");
            var message = new HttpRequestMessage(HttpMethod.Get, uriString);
            if (rangeHeader != null) {
                message.Headers.Range = rangeHeader;
            }

            var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);

            // forward the upstream status (404/500 etc.) instead of masking failures as 200
            Response.StatusCode = (int)response.StatusCode;
            if (response.Content.Headers.ContentRange != null) {
                Response.Headers.Append("Content-Range", response.Content.Headers.ContentRange.ToString());
            }
            if (response.Headers.AcceptRanges != null) {
                Response.Headers.Append("Accept-Ranges", string.Join(", ", response.Headers.AcceptRanges));
            }
            if (response.Content.Headers.ContentLength.HasValue) {
                Response.Headers.ContentLength = response.Content.Headers.ContentLength.Value;
            }

            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            return new FileStreamResult(await response.Content.ReadAsStreamAsync(), mediaType);
        }

        // the encodedUrl segment is base64(utf8(uri)); client garbage must be a 400, not a 500
        static bool TryDecodeUrl(string encodedUrl, out string? uriString) {
            try {
                uriString = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(encodedUrl)));
                return true;
            } catch (FormatException) {
                uriString = null;
                return false;
            }
        }

        internal static RangeHeaderValue? ParseRangeHeader(HttpRequest request) {
            if (!request.Headers.TryGetValue("Range", out var rangeValues)) { return null; }

            var rangeHeader = new RangeHeaderValue();
            foreach (var rangeString in rangeValues) {
                // RangeHeaderValue.Parse handles open-ended (bytes=500-), suffix (bytes=-500)
                // and multiple ranges; throws FormatException on garbage
                try {
                    var parsed = RangeHeaderValue.Parse(rangeString!);
                    foreach (var range in parsed.Ranges) {
                        rangeHeader.Ranges.Add(range);
                    }
                } catch (FormatException) { }
            }

            return rangeHeader.Ranges.Count > 0 ? rangeHeader : null;
        }
    }
}
