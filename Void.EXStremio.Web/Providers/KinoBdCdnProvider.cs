using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers {
    class KinoBdCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        readonly ILogger<MediaProviderBase> logger;

        public override string ServiceName {
            get { return "KinoBD"; }
        }

        public KinoBdCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<MediaProviderBase> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta meta = null) {
            string imdbId = null;
            string kpId = null;
            if (id.StartsWith(imdbPrefix)) {
                imdbId = id;
            } else if (id.StartsWith(kpPrefix)) {
                kpId = id.Substring(kpPrefix.Length);
            }

            if (!string.IsNullOrWhiteSpace(meta?.ImdbId)) {
                imdbId = meta.ImdbId;
            }
            if (!string.IsNullOrWhiteSpace(meta?.KpId)) {
                kpId = meta.KpId;
            }

            var client = httpClientFactory.CreateClient();

            var requestUri = "https://kinobd.net/playerdata";
            var formData = new Dictionary<string, string>();
            if (!string.IsNullOrWhiteSpace(kpId)) {
                formData["kinopoisk"] = kpId.Replace(kpPrefix, "");
            }
            if (!string.IsNullOrWhiteSpace(imdbId)) {
                formData["imdb"] = imdbId;
            }
            //formData["player"] = "collaps,vibix,kinotochka,videoseed,ashdi,hdvb,turbo,alloha,kodik,flixcdn,videocdn,bazon,ustore,pleer,videospider,iframe,moonwalk,cdnmovies,lookbase,kholobok,videoapi,voidboost,ia,ext,nf";
            var content = new FormUrlEncodedContent(formData);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/x-www-form-urlencoded");

            var response = await client.PostAsync(requestUri, content);
            var json = await response.Content.ReadAsStringAsync();

            return Array.Empty<MediaStream>();
        }

        Task<IMediaSource> IMediaProvider.GetMedia(MediaLink link, RangeHeaderValue range) {
            throw new NotImplementedException();
        }
    }
}
