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

        // TODO: enrich meta with data from Cinemeta / TMDB / IMBD
        //       after each enrich try to match with KP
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
            ExtendedMeta meta = null;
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
        public async Task<FileResult> Play(string encodedUrl, [FromQuery]string source, [FromQuery]MediaFormatType format, [FromQuery]string quality, CancellationToken cancellationToken) {
            var uriString = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(encodedUrl)));
            var mediaLink = new MediaLink(new Uri(uriString), source, format, quality);

            var mediaProvider = HttpContext.RequestServices.GetServices<IMediaProvider>().FirstOrDefault(x => x.CanGetMedia(mediaLink));
            if (mediaProvider == null) {
                logger?.LogWarning($"No provider found to handle the request: (source: {source}, format: {format}, quality: {quality})");
                throw new InvalidDataException("No provider found to handle the request.");
            }

            var rangeHeader = ParseRangeHeader(Request);

            var media = await mediaProvider.GetMedia(mediaLink, rangeHeader, cancellationToken);

            FileResult file;
            if (media is StreamMediaSource streamMedia) {
                file = File(streamMedia.Stream, streamMedia.ContentType, true);

                if (!string.IsNullOrWhiteSpace(streamMedia.AcceptRanges)) {
                    Response.Headers.Append("Accept-Ranges", streamMedia.AcceptRanges);
                }
                if (!string.IsNullOrWhiteSpace(streamMedia.ContentRange)) {
                    Response.Headers.Append("Content-Range", streamMedia.ContentRange);
                    Response.StatusCode = (int)HttpStatusCode.PartialContent;
                }
                Response.Headers.Append("Content-Length", streamMedia.ContentLength.ToString());
            } else if (media is PlaylistMediaSource playlistMedia) {
                file = File(playlistMedia.Content, playlistMedia.ContentType);
            } else {
                throw new InvalidDataException("Uknown media type.");
            }

            return file;
        }

        [HttpGet("/stream/proxy/{**encodedUrl}")]
        [HttpHead("/stream/proxy/{**encodedUrl}")]
        public async Task<FileResult> Proxy(string encodedUrl, CancellationToken cancellationToken) {
            var uriString = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(encodedUrl)));

            if (await playlistRewriter.IsPlaylistAsync(uriString, cancellationToken)) {
                var (content, contentType) = await playlistRewriter.FetchRewrittenAsync(Request, uriString, cancellationToken);
                return new FileContentResult(content, contentType);
            }

            RangeHeaderValue rangeHeader = null;
            if (uriString.EndsWith(".mp4")) {
                rangeHeader = ParseRangeHeader(Request);
            }

            var client = httpClientFactory.CreateClient("proxy");
            var message = new HttpRequestMessage(HttpMethod.Get, uriString);
            if (rangeHeader != null) {
                message.Headers.Range = rangeHeader;
            }

            var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.Content.Headers.ContentRange != null) {
                Response.Headers.Append("Content-Range", response.Content.Headers.ContentRange.ToString());
                Response.StatusCode = (int)HttpStatusCode.PartialContent;
            }
            if (response.Headers.AcceptRanges != null) {
                Response.Headers.Append("Accept-Ranges", string.Join(", ", response.Headers.AcceptRanges));
            }
            if (response.Content.Headers.ContentLength.HasValue) {
                Response.Headers.ContentLength = response.Content.Headers.ContentLength.Value;
            }

            return new FileStreamResult(await response.Content.ReadAsStreamAsync(), response.Content.Headers.ContentType.MediaType);
        }

        static RangeHeaderValue ParseRangeHeader(HttpRequest request) {
            if (!request.Headers.TryGetValue("Range", out var rangeValues)) { return null; }

            var rangeHeader = new RangeHeaderValue();
            foreach (var rangeString in rangeValues) {
                var parts = rangeString.Replace("bytes=", "").Split('-', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0 || !long.TryParse(parts[0], out var start)) { continue; }

                long end = 0;
                if (parts.Length > 1 && !long.TryParse(parts[1], out end)) { continue; }
                rangeHeader.Ranges.Add(new RangeItemHeaderValue(start, parts.Length > 1 ? end : (long?)null));
            }

            return rangeHeader.Ranges.Count > 0 ? rangeHeader : null;
        }
    }
}