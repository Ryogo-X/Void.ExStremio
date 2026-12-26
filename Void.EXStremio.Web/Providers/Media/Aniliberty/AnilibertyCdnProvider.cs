using System.Net.Http.Headers;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Aniliberty.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Aniliberty {
    // AniLiberty (AniLibria) - ru anime fansub cdn. Releases carry no imdb/kp ids (only
    // MAL/Shikimori), so matching is title-based: the enriched meta's titles are searched
    // against /app/search/releases and the best-scoring hit wins. Episodes come from
    // /anime/releases/{alias}?include=episodes with direct VOD hls links (cache.libria.fun,
    // no referer needed) handed to the player as-is - nothing is proxied.
    class AnilibertyCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        const string apiBaseUri = "https://aniliberty.top/api/v1";
        const string searchUri = apiBaseUri + "/app/search/releases?query=[query]";
        const string episodesUri = apiBaseUri + "/anime/releases/[alias]?include=episodes";

        // a hit below this name-similarity score is not the requested title
        const float MatchThreshold = 55f;
        // an exact name match short-circuits the remaining search queries
        const float ExactMatchScore = 95f;

        readonly string CACHE_KEY_SEARCH;
        readonly string CACHE_KEY_EPISODES;
        readonly string CACHE_KEY_STREAMS;

        readonly ILogger<AnilibertyCdnProvider> logger;

        public override string ServiceName {
            get { return "AniLiberty"; }
        }

        public AnilibertyCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<AnilibertyCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;

            CACHE_KEY_SEARCH = $"{ServiceName}:SEARCH:[id]";
            CACHE_KEY_EPISODES = $"{ServiceName}:EPISODES:[alias]";
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            // AniLiberty has no imdb/kp ids - releases are matched by title from the enriched meta
            if (meta == null) { return []; }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[se]", seKey);
            var cachedStreams = cache.Get<MediaStream[]>(ckStreams);
            if (cachedStreams != null) { return cachedStreams; }

            var release = await FindReleaseAsync(id, meta, cancellationToken);
            if (release == null || string.IsNullOrWhiteSpace(release.Alias)) { return []; }

            var episodes = await GetEpisodesAsync(release.Alias, cancellationToken);
            AnilibertyEpisode? item;
            if (season.HasValue) {
                // AniLiberty releases are per-season works - only season 1 exists
                if (season.Value != 1) { return []; }
                item = episodes.FirstOrDefault(x => x.Ordinal == episode);
            } else {
                // movie - the single episode
                item = episodes.FirstOrDefault();
            }
            if (item == null) { return []; }

            var title = item.Name ?? item.NameEnglish ?? release.Name?.Main;
            var streams = new List<MediaStream>();
            // one tier per dub - the release carries the same russian voice-over at every
            // resolution, so only the highest one it actually has is exposed
            if (!string.IsNullOrWhiteSpace(item.Hls1080)) {
                AddStream(streams, title, item.Hls1080, 1080);
            } else if (!string.IsNullOrWhiteSpace(item.Hls720)) {
                AddStream(streams, title, item.Hls720, 720);
            } else if (!string.IsNullOrWhiteSpace(item.Hls480)) {
                AddStream(streams, title, item.Hls480, 480);
            }

            if (streams.Count == 0) {
                logger.LogWarning("AniLiberty: release {Alias} episode {Episode} has no hls links", release.Alias, episode);
                return [];
            }

            // only non-empty results are cached - an unavailable episode (not published yet on
            // ongoing releases) must be retried on the next request
            var streamsArray = streams.ToArray();
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            return streamsArray;
        }

        void AddStream(List<MediaStream> streams, string? title, string? url, int quality) {
            if (string.IsNullOrWhiteSpace(url)) { return; }

            streams.Add(new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = $"[{ServiceName}]\n[{quality}p]",
                Title = title,
                // the hls renditions carry the AniLibria russian dub only
                Translation = "RU",
                Quality = quality,
                Url = url
            });
        }

        // searches each candidate title in turn and keeps the best-scoring release across all
        // queries; results are cached per source id so repeated requests skip the search
        async Task<AnilibertyRelease?> FindReleaseAsync(string id, ExtendedMeta meta, CancellationToken cancellationToken) {
            var ckSearch = CACHE_KEY_SEARCH.Replace("[id]", id);
            var candidates = cache.Get<AnilibertyRelease[]>(ckSearch);
            if (candidates == null) {
                candidates = [];
                var best = (AnilibertyRelease?)null;
                var bestScore = 0f;
                foreach (var query in BuildSearchQueries(meta)) {
                    var releases = await SearchAsync(query, cancellationToken);
                    if (releases == null || releases.Length == 0) { continue; }

                    foreach (var release in releases) {
                        var score = ScoreRelease(query, release, meta);
                        if (score <= bestScore) { continue; }

                        best = release;
                        bestScore = score;
                    }

                    // an exact match cannot be beaten - stop querying
                    if (bestScore >= ExactMatchScore) { break; }
                }

                if (best != null && bestScore >= MatchThreshold) {
                    candidates = [best];
                } else {
                    // negative cache - avoid hammering the search on repeated misses
                    cache.Set(ckSearch, candidates, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                    logger.LogWarning("AniLiberty: no release matched for {Id} (best score: {Score})", id, bestScore);
                    return null;
                }

                cache.Set(ckSearch, candidates, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            }

            return candidates.FirstOrDefault();
        }

        // candidate titles in priority order: the base name first, then alternative titles,
        // then localized ones (russian first - AniLiberty is a ru site)
        static IEnumerable<string> BuildSearchQueries(ExtendedMeta meta) {
            var queries = new List<string>();
            if (!string.IsNullOrWhiteSpace(meta.Name)) { queries.Add(meta.Name); }
            queries.AddRange(meta.AlternativeTitles.Where(x => !string.IsNullOrWhiteSpace(x)));
            queries.AddRange(meta.LocalizedTitles
                .Where(x => !string.IsNullOrWhiteSpace(x.Title) && x.LangCode.Equals("ru", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Title));
            queries.AddRange(meta.LocalizedTitles
                .Where(x => !string.IsNullOrWhiteSpace(x.Title) && !x.LangCode.Equals("ru", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Title));

            return queries.Distinct(StringComparer.OrdinalIgnoreCase);
        }

        // name similarity (best over the release's ru/romaji/alternative names) plus a year
        // bonus that breaks ties between sequels and spin-offs with similar names
        static float ScoreRelease(string query, AnilibertyRelease release, ExtendedMeta meta) {
            var score = 0f;
            foreach (var name in new[] { release.Name?.Main, release.Name?.English, release.Name?.Alternative }) {
                score = Math.Max(score, MediaNameSimilarity.Calculate(query, name));
            }

            var year = meta.GetYear();
            if (year.HasValue && release.Year == year.Value) { score += 15f; }

            return score;
        }

        async Task<AnilibertyRelease[]?> SearchAsync(string query, CancellationToken cancellationToken) {
            var client = GetHttpClient();
            var uri = searchUri.Replace("[query]", Uri.EscapeDataString(query));
            using var response = await client.GetAsync(uri, cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("AniLiberty: search for {Query} failed: {StatusCode}", query, response.StatusCode);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return await JsonSerializerExt.DeserializeAsync<AnilibertyRelease[]>(json);
        }

        async Task<AnilibertyEpisode[]> GetEpisodesAsync(string alias, CancellationToken cancellationToken) {
            var ckEpisodes = CACHE_KEY_EPISODES.Replace("[alias]", alias);
            var episodes = cache.Get<AnilibertyEpisode[]>(ckEpisodes);
            if (episodes != null) { return episodes; }

            { var client = GetHttpClient();
                var uri = episodesUri.Replace("[alias]", Uri.EscapeDataString(alias));
                using var response = await client.GetAsync(uri, cancellationToken);
                if (!response.IsSuccessStatusCode) {
                    logger.LogWarning("AniLiberty: episodes for {Alias} failed: {StatusCode}", alias, response.StatusCode);
                    return [];
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var episodesResponse = await JsonSerializerExt.DeserializeAsync<AnilibertyEpisodesResponse>(json);
                episodes = episodesResponse?.Episodes ?? [];
                // the api returns episodes ordered by ordinal; sort anyway so the movie's
                // single-episode pick is deterministic
                episodes = episodes.OrderBy(x => x.Ordinal).ToArray();

                cache.Set(ckEpisodes, episodes, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            }

            return episodes;
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: AniLiberty streams are direct hls urls
            throw new NotSupportedException("AnilibertyCdnProvider serves direct hls urls; /stream/play is not used.");
        }
    }
}