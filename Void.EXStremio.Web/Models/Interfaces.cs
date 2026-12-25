using System.Net.Http.Headers;
using Void.EXStremio.Web.Models.Kinopoisk;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Models {
    interface IMetadataProvider {
        Task<ExtendedMeta?> GetMetadataAsync(string type, string id, CancellationToken cancellationToken = default);
    }

    interface IAdditionalMetadataProvider {
        bool CanGetAdditionalMetadata(string id);
        Task<ExtendedMeta?> GetAdditionalMetadataAsync(string type, string id, CancellationToken cancellationToken = default);
    }

    interface ICatalogProvider {
        Task<CatalogResponse<KinopoiskMeta>> GetAsync(string type, string searchQuery, CancellationToken cancellationToken = default);
    }

    interface IKinopoiskIdProvider {
        Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default);
    }

    interface IKinopoiskFallbackIdProvider {
        Task<string> GetKinopoiskIdAsync(ExtendedMeta meta, CancellationToken cancellationToken = default);
    }

    interface IMediaProvider {
        string ServiceName { get; }

        bool CanGetStreams(string id);
        bool CanGetMedia(MediaLink link);
        Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default);
        Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default);
    }

    interface IProxifiedMediaProvider : IMediaProvider {
        bool CanHandleUri(string uri);
        string ToAbsoluteUri(string baseUri, string relativeUri);
    }
}
