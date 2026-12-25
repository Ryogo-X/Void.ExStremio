using Microsoft.Extensions.Caching.Memory;

namespace Void.EXStremio.Web.Providers.Media {
    abstract class MediaProviderBase {
        readonly protected IHttpClientFactory httpClientFactory;
        readonly protected IMemoryCache cache;

        public abstract string ServiceName { get; }

        protected MediaProviderBase(IHttpClientFactory httpClientFactory, IMemoryCache cache) {
            this.httpClientFactory = httpClientFactory;
            this.cache = cache;
        }

        protected virtual HttpClient GetHttpClient() {
            return httpClientFactory.CreateClient(GetType().Name);
        }
    }
}