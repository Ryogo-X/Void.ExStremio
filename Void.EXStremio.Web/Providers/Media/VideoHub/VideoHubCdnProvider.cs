using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.VideoHub.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.VideoHub {
    // VideoHub (cdnvideohub.com) - ru videobalanser with a keyless player api
    // (plapi.cdnvideohub.com). The catalog is keyed by kinopoisk/imdb id only (no search):
    // the playlist endpoint answers with the title's voices - one vk video per dub for
    // movies, per season/episode/voice for serials - plus a short-lived playback token
    // (vt); the video endpoint exchanges vkId + vt for the vk okcdn hls master. Two walls:
    // the video endpoint 403s without a browser user-agent and the origin header of an
    // embedding site the publisher allows (lostfilm5.org), and the vk cdn edge 400s the
    // firefox baseline user-agent - so the provider gets a chrome named client. The master
    // carries extension-less root-relative variant uris (/expires/.../video/) and binds its
    // segments to the fetching ip (srcIp in the signature), so playback goes through
    // /stream/proxy like lordfilm's. Titles the catalog doesn't carry answer 204/empty.
    class VideoHubCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        // public publisher id - not a secret (lampac's default; lostfilm5.org embeds the same one)
        const string pubId = "270";

        const string apiBaseUri = "https://plapi.cdnvideohub.com/api/v1/player/sv";
        const string playlistUri = apiBaseUri + "/playlist?pub=[pub]&aggr=[aggr]&id=[id]&inct=true";
        const string videoUri = apiBaseUri + "/video/[vkId]?vt=[vt]";

        // the video endpoint 403s without the origin of a site the publisher allows
        const string apiOrigin = "https://lostfilm5.org";

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<VideoHubCdnProvider> logger;

        public override string ServiceName {
            get { return "VideoHub"; }
        }

        public VideoHubCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<VideoHubCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;

            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
            CACHE_KEY_EMPTY = $"{ServiceName}:EMPTY:[id]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[se]", seKey);
            var cachedStreams = cache.Get<MediaStream[]>(ckStreams);
            if (cachedStreams != null) { return cachedStreams; }

            // the playlist is fetched fresh on every call: its vt token is short-lived and
            // the video endpoint rejects stale ones
            var playlist = await GetPlaylistAsync(id, cancellationToken);
            if (playlist == null) { return []; }
            if (playlist.Items == null || playlist.Items.Length == 0) {
                // negative cache - the catalog doesn't carry the title; avoid hammering the api
                cache.Set(CACHE_KEY_EMPTY.Replace("[id]", id), true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            var items = SelectItems(playlist, season, episode);
            if (items.Count == 0) { return []; }

            var title = playlist.IsSerial
                ? $"S{items[0].Season} E{items[0].Episode}"
                : meta?.Name ?? playlist.TitleName;

            var results = new List<MediaStream>();
            foreach (var item in items) {
                var hlsUrl = await GetHlsUrlAsync(playlist.Vt, item.VkId, cancellationToken);
                if (string.IsNullOrWhiteSpace(hlsUrl)) { continue; }

                var quality = await ProbeQualityAsync(hlsUrl, cancellationToken);
                results.Add(BuildStream(hlsUrl, item, title, quality));
            }

            if (results.Count == 0) { return []; }

            var streamsArray = results.ToArray();
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        // 204 (title not in the catalog) answers null; empty catalogs are negative-cached by
        // the caller. Transient failures answer null without a negative cache entry.
        async Task<VideoHubPlaylist?> GetPlaylistAsync(string id, CancellationToken cancellationToken) {
            var ckEmpty = CACHE_KEY_EMPTY.Replace("[id]", id);
            if (cache.Get<bool>(ckEmpty)) { return null; }

            var aggr = id.StartsWith(imdbPrefix) ? "imdb" : "kp";
            // the kp query param expects the bare numeric id (kp447301 -> 447301)
            var apiId = id.StartsWith(kpPrefix) ? id.Substring(kpPrefix.Length) : id;
            var uri = playlistUri
                .Replace("[pub]", pubId)
                .Replace("[aggr]", aggr)
                .Replace("[id]", apiId);

            var json = await FetchApiAsync(uri, cancellationToken);
            if (string.IsNullOrWhiteSpace(json)) { return null; }

            try {
                return await JsonSerializerExt.DeserializeAsync<VideoHubPlaylist>(json);
            } catch (JsonException) {
                // error pages from the api come back as html - treat as a failure
                logger.LogWarning("VideoHub: playlist for {Id} was not json", id);
                return null;
            }
        }

        // movies carry one item per voice-over; serials one per season/episode/voice. A serial
        // requested without season/episode gets the first episode of the first season.
        static List<VideoHubItem> SelectItems(VideoHubPlaylist playlist, int? season, int? episode) {
            var items = playlist.Items!;

            if (!playlist.IsSerial) {
                return items.Where(x => !string.IsNullOrWhiteSpace(x.VkId)).ToList();
            }

            var seasons = items.Select(x => x.Season).Distinct().OrderBy(x => x).ToList();
            var seasonNumber = season ?? seasons.FirstOrDefault();
            var seasonItems = items.Where(x => x.Season == seasonNumber).ToList();
            if (seasonItems.Count == 0) { return []; }

            if (episode.HasValue) {
                return seasonItems.Where(x => x.Episode == episode.Value && !string.IsNullOrWhiteSpace(x.VkId)).ToList();
            }

            var firstEpisode = seasonItems.Min(x => x.Episode);
            return seasonItems.Where(x => x.Episode == firstEpisode && !string.IsNullOrWhiteSpace(x.VkId)).ToList();
        }

        // exchanges vkId + the playlist's vt for the vk okcdn master. The endpoint 403s
        // without the origin header (and a browser user-agent, which the named client carries).
        async Task<string?> GetHlsUrlAsync(string? vt, string? vkId, CancellationToken cancellationToken) {
            if (string.IsNullOrWhiteSpace(vt) || string.IsNullOrWhiteSpace(vkId)) { return null; }

            var uri = videoUri
                .Replace("[vkId]", Uri.EscapeDataString(vkId))
                .Replace("[vt]", Uri.EscapeDataString(vt));

            var json = await FetchApiAsync(uri, cancellationToken);
            if (string.IsNullOrWhiteSpace(json)) { return null; }

            VideoHubVideo? video;
            try {
                video = await JsonSerializerExt.DeserializeAsync<VideoHubVideo>(json);
            } catch (JsonException) {
                return null;
            }

            if (video == null || (!string.IsNullOrEmpty(video.Status) && video.Status != "STATUS_OK")) {
                logger.LogWarning("VideoHub: video {VkId} answered with status {Status}", vkId, video?.Status);
                return null;
            }

            // the lampac module reads sources.hlsUrl with a top-level hlsUrl fallback
            return video.Sources?.HlsUrl ?? video.HlsUrl;
        }

        async Task<string?> FetchApiAsync(string url, CancellationToken cancellationToken) {
            var client = GetHttpClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("origin", apiOrigin);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NoContent) { return null; }
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("VideoHub: api fetch failed ({StatusCode}) for {Url}", response.StatusCode, url);
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        // the master is a multi-quality playlist - its highest RESOLUTION is the stream's
        // quality. The vk edge rejects the firefox baseline user-agent, so this runs through
        // the provider's chrome named client.
        async Task<int> ProbeQualityAsync(string masterUrl, CancellationToken cancellationToken) {
            try {
                using var response = await GetHttpClient().GetAsync(masterUrl, cancellationToken);
                if (!response.IsSuccessStatusCode) { return 0; }

                var master = await response.Content.ReadAsStringAsync(cancellationToken);
                var height = 0;
                foreach (Match m in Regex.Matches(master, "RESOLUTION=[0-9]+x(?<height>[0-9]+)")) {
                    if (int.TryParse(m.Groups["height"].Value, out var h) && h > height) { height = h; }
                }
                return height;
            } catch (HttpRequestException) {
                return 0;
            }
        }

        MediaStream BuildStream(string url, VideoHubItem item, string? title, int quality) {
            // the voice-over (studio for serials, type for movies) keeps same-title streams
            // distinguishable - the aggregator dedupes on name+title
            var voice = !string.IsNullOrWhiteSpace(item.VoiceStudio) ? item.VoiceStudio : item.VoiceType;
            var streamTitle = string.IsNullOrWhiteSpace(voice)
                ? title
                : string.IsNullOrWhiteSpace(title) ? voice : $"{title} [{voice}]";

            return new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                Title = streamTitle,
                Translation = voice,
                Quality = quality,
                // the master binds its segments to the fetching ip - fetch via the proxy
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            };
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: videohub streams go through /stream/proxy
            throw new NotSupportedException("VideoHubCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }
    }
}