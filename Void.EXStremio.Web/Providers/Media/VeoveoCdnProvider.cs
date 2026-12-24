using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media {
    class VeoveoCdnProvider : MediaProviderBase, IMediaProvider, IProxifiedMediaProvider, IInitializableProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string apiUri = "https://api.rstprgapipt.com/";
        const string contentBaseUri = "https://api.rstprgapipt.com/content-router/r/";
        const string imdbBaseUri = "https://api.rstprgapipt.com/balancer-api/iframe?imdb=[ID]";
        const string kpBaseUri = "https://api.rstprgapipt.com/balancer-api/iframe?kp=[ID]";

        const string apiBaseUri = "https://api.rstprgapipt.com/balancer-api/proxy/playlists";
        const string apiMetaUri = "/catalog-api/contents/[CNT_ID]";
        const string apiSeasonsUri = "/catalog-api/contents/[CNT_ID]/seasons";
        const string apiEpisodesUri = "/catalog-api/episodes?content-id=[CNT_ID]";

        readonly string CACHE_KEY_ID;


        readonly ILogger<MediaProviderBase> logger;

        public override string ServiceName {
            get { return "VeoVeo"; }
        }

        public VeoveoCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<MediaProviderBase> logger) : base(httpClientFactory, cache) { 
            this.logger = logger;

            CACHE_KEY_ID = $"{ServiceName}:ID:[ID]";
        }

        public bool IsInitialized { get; private set; }
        public bool IsReady => IsInitialized;

        public Task Initialize() {
            // content ids are resolved per request; nothing to warm up
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta meta = null) {
            var cacheKey = CACHE_KEY_ID.Replace("[ID]", id);

            var client = httpClientFactory.CreateClient(nameof(VeoveoCdnProvider));
            // the iframe endpoint only serves the content-id shell when the veoveo.io referer is present
            client.DefaultRequestHeaders.Referrer = new Uri("https://veoveo.io/");
            // the kp query param expects the bare numeric id (kp447301 -> 447301)
            var apiId = id.StartsWith(kpPrefix) ? id.Substring(kpPrefix.Length) : id;
            string baseUri = null;
            if (id.StartsWith(imdbPrefix)) {
                baseUri = imdbBaseUri;
            } else if (id.StartsWith(kpPrefix)) {
                baseUri = kpBaseUri;
            } else {
                logger.LogWarning($"VeoVeoCdnProvider: Unsupported id format: {id}");
                return await Task.FromResult(new MediaStream[0]);
            }

            string? contentId;
            HttpResponseMessage response = null;
            if (!cache.TryGetValue(cacheKey, out contentId)) {
                response = await client.GetAsync(baseUri.Replace("[ID]", apiId));
                if (!response.IsSuccessStatusCode) {
                    // negative cache - avoid hammering the iframe endpoint on repeated failures
                    cache.Set(cacheKey, string.Empty, TimeSpan.FromMinutes(1));
                    logger.LogError($"VeoVeoCdnProvider: Failed to get content-id for: {id}. Status code: {response.StatusCode}");

                    return await Task.FromResult(new MediaStream[0]);
                }

                var html = await response.Content.ReadAsStringAsync();
                //var apiBaseUri = Regex.Match(html, "window.ENV_BASE_URL='(?<api_base>.*?)';").Groups["api_base"].Value;
                var newContentId = Regex.Match(html, "window.MOVIE_ID=(?<id>[0-9]*?);").Groups["id"].Value;
                if (string.IsNullOrWhiteSpace(newContentId)) {
                    cache.Set(cacheKey, string.Empty, TimeSpan.FromMinutes(1));
                    logger.LogError($"VeoVeoCdnProvider: Failed to get content-id for: {id}. Status code: {response.StatusCode}");

                    return await Task.FromResult(new MediaStream[0]);
                }

                cache.Set(cacheKey, newContentId, TimeSpan.FromHours(24));
                contentId = newContentId;
            }

            if (string.IsNullOrWhiteSpace(contentId)) {
                return await Task.FromResult(new MediaStream[0]);
            }

            response = await client.GetAsync(apiBaseUri + apiEpisodesUri.Replace("[CNT_ID]", contentId));
            if (!response.IsSuccessStatusCode) {
                logger.LogError($"VeoVeoCdnProvider: Failed to get streams for content-id {contentId}. Status code: {response.StatusCode}");

                return await Task.FromResult(new MediaStream[0]);
            }

            var episodeJson = await response.Content.ReadAsStringAsync();
            var episodeItems = await JsonSerializerExt.DeserializeAsync<EpisodeItem[]>(episodeJson);
            EpisodeItem item = null;
            if (season.HasValue && episode.HasValue) {
                item = episodeItems.FirstOrDefault(x => x.Season?.Order == season && x.Order == episode);
            } else {
                item = episodeItems.FirstOrDefault();
            }

            if (item == null) {
                logger.LogError($"VeoVeoCdnProvider: Failed to get streams for content-id {contentId} - cannot get episode. Status code: {response.StatusCode}");

                return await Task.FromResult(new MediaStream[0]);
            }

            // movies have a null master path - the file lives in the first episode variant
            var url = item.m3u8MasterFilePath;
            if (string.IsNullOrWhiteSpace(url) || (url.EndsWith(".mp4") && item.EpisodeVariants?.FirstOrDefault()?.Filepath?.EndsWith(".m3u8") == true)) {
                url = item.EpisodeVariants?.FirstOrDefault()?.Filepath;
            }
            if (string.IsNullOrWhiteSpace(url)) {
                logger.LogError($"VeoVeoCdnProvider: Failed to get stream url for content-id {contentId}.");

                return await Task.FromResult(new MediaStream[0]);
            }

            var stream = new MediaStream();
            stream.ProviderName = ServiceName;
            stream.Name = $"[{ServiceName}]";
            stream.Title = item.Title;
            if (string.IsNullOrWhiteSpace(stream.Title) && meta != null) {
                stream.Title = meta.Name;
            }

            stream.Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url));

            return await Task.FromResult(new MediaStream[] { stream });
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue range = null) {
            throw new NotImplementedException();
        }

        #region IProxifiedMediaProvider
        public bool CanHandleUri(string uri) {
            return uri.StartsWith(apiUri);
        }

        public string ToAbsoluteUri(string uri, string relativeUri) {
            if (!CanHandleUri(uri)) {
                logger.LogError($"VeoVeoCdnProvider: Cannot handle uri: {uri}");
                throw new InvalidDataException("Cannot handle uri");
            }

            var newUri = contentBaseUri;
            if (relativeUri.StartsWith("/")) {
                newUri = newUri.TrimEnd('/');
            }
            newUri += relativeUri;

            return newUri;
        }
        #endregion

        public class EpisodeItem {
            public int Id { get; set; }
            public string Title { get; set; }
            public string OriginalTitle { get; set; }
            public object Description { get; set; }
            public string m3u8MasterFilePath { get; set; }
            public int Order { get; set; }
            public SeasonInfo Season { get; set; }
            public object WatchedAt { get; set; }
            public object WatchProgress { get; set; }
            public bool? IsCompleted { get; set; }
            public double? UploadDate { get; set; }
            public List<EpisodeVariant> EpisodeVariants { get; set; }
        }

        public class SeasonInfo {
            public int Id { get; set; }
            public int Order { get; set; }
        }

        public class EpisodeVariant {
            public int Id { get; set; }
            public int EpisodeId { get; set; }
            public int Duration { get; set; }
            public string Filepath { get; set; }
            public string PreviewImageFilepath { get; set; }
            public string Title { get; set; }
        }
    }
}
