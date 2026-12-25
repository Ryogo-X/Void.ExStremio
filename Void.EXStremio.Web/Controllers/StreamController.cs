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

        // GET /stream/movie/tt0032138
        [HttpGet("/stream/{type}/{sourceId}")]
        public async Task<JsonResult> GetAsync(string type, string sourceId, CancellationToken cancellationToken) {
            var parts = sourceId.Replace(".json", "").Split(':');

            var id = parts[0];
            int? season = null;
            int? episode = null;
            if (parts.Length > 2 && int.TryParse(parts[1], out var seasonNumber) && int.TryParse(parts[2], out var episodeNumber)) {
                season = seasonNumber;
                episode = episodeNumber;
            }

            var ids = new List<string> { id };
            ExtendedMeta? meta = null;
            if (id.StartsWith("tt")) {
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

            var media = await mediaProvider.GetMedia(mediaLink, rangeHeader, cancellationToken);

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
        public async Task<IActionResult> Proxy(string encodedUrl, CancellationToken cancellationToken) {
            if (!TryDecodeUrl(encodedUrl, out var uriString) || !Uri.TryCreate(uriString, UriKind.Absolute, out _)) {
                return BadRequest("Invalid encoded url.");
            }

            if (await playlistRewriter.IsPlaylistAsync(uriString, cancellationToken)) {
                var (content, contentType, statusCode) = await playlistRewriter.FetchRewrittenAsync(Request, uriString, cancellationToken);
                // forward the upstream status (404/500 etc.) instead of masking failures as 200
                Response.StatusCode = statusCode;
                return new FileContentResult(content, contentType);
            }

            RangeHeaderValue? rangeHeader = null;
            if (uriString.EndsWith(".mp4")) {
                rangeHeader = ParseRangeHeader(Request);
            }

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
