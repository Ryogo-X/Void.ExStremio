using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.LordFilm.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.LordFilm {
    // LordFilm (lordfilm5.pro) - ru DLE site, no id-based api: releases are matched by title
    // from the enriched meta (like Aniliberty). The post page embeds a datavex/nextembed
    // player (//api.datavex.ws/embed/movie/{id}); its html carries the stream sources -
    // movie: source:{hls,dash,...}, serial: playlist:{seasons:[...]}. The hls masters live
    // on *.interkh.com and bind their segments to the ip that fetched the master, so the
    // urls go through /stream/proxy like veoveo's. The site answers behind a get_jhash js
    // challenge - LordFilmSession solves it and keeps the mirror cookies.
    class LordFilmCdnProvider : MediaProviderBase, IProxifiedMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        // entry host only - the site redirects to a live mirror (rg/we/...), the session follows
        const string entryHost = "https://gw.lordfilm5.pro";

        // a hit below this name-similarity score is not the requested title
        const float MatchThreshold = 55f;

        readonly string CACHE_KEY_POST;
        readonly string CACHE_KEY_EMBED;

        readonly LordFilmSession session;
        readonly ILogger<LordFilmCdnProvider> logger;

        public override string ServiceName {
            get { return "LordFilm"; }
        }

        public LordFilmCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<LordFilmCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
            session = new LordFilmSession(entryHost, httpClientFactory);

            CACHE_KEY_POST = $"{ServiceName}:POST:[id]";
            CACHE_KEY_EMBED = $"{ServiceName}:EMBED:[post]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            // lordfilm has no imdb/kp ids - posts are matched by title from the enriched meta
            if (meta == null) { return []; }

            var post = await FindPostAsync(id, meta, season.HasValue, cancellationToken);
            if (post == null) { return []; }

            var embed = await GetEmbedAsync(post.Uri, cancellationToken);
            if (embed == null) { return []; }

            LordFilmEpisode? episodeItem = null;
            string? masterUrl;
            string? title;
            string[]? audioNames;
            LordFilmCc[]? cc;

            if (embed.Movie != null && !season.HasValue) {
                masterUrl = embed.Movie.Hls;
                title = meta.Name;
                audioNames = embed.Movie.AudioNames;
                cc = embed.Movie.Cc;
            } else {
                var seasons = embed.Seasons;
                if (seasons == null || seasons.Length == 0) { return []; }

                // a serial requested without season/episode gets the first episode of season 1
                var seasonNumber = season ?? seasons[0].Season;
                var seasonItem = seasons.FirstOrDefault(x => x.Season == seasonNumber) ?? seasons[0];
                episodeItem = seasonItem.Episodes.FirstOrDefault(x => int.TryParse(x.Episode, out var ep) && ep == episode);
                if (episodeItem == null && !episode.HasValue) {
                    episodeItem = seasonItem.Episodes.FirstOrDefault();
                }
                if (episodeItem == null) { return []; }

                masterUrl = episodeItem.Hls;
                title = episodeItem.Title ?? meta.Name;
                audioNames = episodeItem.AudioNames;
                cc = episodeItem.Cc;
            }

            if (string.IsNullOrWhiteSpace(masterUrl)) { return []; }

            var quality = await ProbeQualityAsync(masterUrl!, cancellationToken);

            var stream = new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                Title = title,
                // the master carries every voice-over as an audio track (rus0, ukr6, eng8...)
                Quality = quality,
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(masterUrl!)),
                Subtitles = BuildSubtitles(cc)
            };

            return [stream];
        }

        Subtitles[]? BuildSubtitles(LordFilmCc[]? cc) {
            if (cc == null || cc.Length == 0) { return null; }

            return cc
                .Where(x => !string.IsNullOrWhiteSpace(x.Url))
                .Select(x => new Subtitles() {
                    Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Url)),
                    Lang = ResolveSubtitleLang(x.Name)
                })
                .ToArray();
        }

        // the cc names are free-form ("Укр. повні - 1", "Eng. full - 2") - map to iso 639
        static string? ResolveSubtitleLang(string name) {
            if (name.Contains("eng", StringComparison.OrdinalIgnoreCase)) { return "en"; }
            if (name.Contains("укр", StringComparison.OrdinalIgnoreCase) || name.Contains("ukr", StringComparison.OrdinalIgnoreCase)) { return "uk"; }
            if (name.Contains("рус", StringComparison.OrdinalIgnoreCase)) { return "ru"; }

            return null;
        }

        // searches each candidate title in turn and keeps the best-scoring post across all
        // queries; the winner is cached per source id so repeated requests skip the search
        async Task<LordFilmSearchItem?> FindPostAsync(string id, ExtendedMeta meta, bool isSerialRequest, CancellationToken cancellationToken) {
            var ckPost = CACHE_KEY_POST.Replace("[id]", id);
            var cached = cache.Get<LordFilmSearchItem[]>(ckPost);
            if (cached != null) { return cached.FirstOrDefault(); }

            var best = (LordFilmSearchItem?)null;
            var bestScore = 0f;
            foreach (var query in BuildSearchQueries(meta)) {
                var html = await session.Search(query, cancellationToken);
                if (string.IsNullOrWhiteSpace(html)) { continue; }

                var items = ParseSearch(html);
                foreach (var item in items) {
                    var score = ScoreItem(query, item, meta, isSerialRequest);
                    if (score <= bestScore) { continue; }

                    best = item;
                    bestScore = score;
                }
            }

            if (best == null || bestScore < MatchThreshold) {
                // negative cache - avoid hammering the search on repeated misses
                cache.Set<LordFilmSearchItem[]>(ckPost, [], new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                logger.LogWarning("LordFilm: no post matched for {Id} (best score: {Score})", id, bestScore);
                return null;
            }

            cache.Set<LordFilmSearchItem[]>(ckPost, [best], new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            return best;
        }

        // candidate titles in priority order: the base name first, then alternative titles,
        // then localized ones (russian first - lordfilm is a ru site)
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

        // name similarity plus a year bonus and a movie/serial bonus: the request's season
        // presence says whether the caller expects a serial
        static float ScoreItem(string query, LordFilmSearchItem item, ExtendedMeta meta, bool isSerialRequest) {
            // search hits carry "Name: Season N" style suffixes - score the head only
            var colon = item.Name.IndexOf(':');
            var head = colon > 0 ? item.Name.Substring(0, colon) : item.Name;

            var score = Math.Max(
                MediaNameSimilarity.Calculate(query, item.Name),
                MediaNameSimilarity.Calculate(query, head));

            var year = meta.GetYear();
            if (year.HasValue && item.Year.Trim() == year.Value.ToString()) { score += 15f; }

            var isSerial = item.Uri.Contains("/serialy/", StringComparison.Ordinal) || item.Uri.Contains("/show/", StringComparison.Ordinal);
            score += isSerial == isSerialRequest ? 15f : -15f;

            return score;
        }

        // the post page -> the datavex/nextembed player url -> the parsed embed model
        async Task<LordFilmEmbed?> GetEmbedAsync(string postUri, CancellationToken cancellationToken) {
            var ckEmbed = CACHE_KEY_EMBED.Replace("[post]", postUri);
            var cached = cache.Get<LordFilmEmbed>(ckEmbed);
            if (cached != null) { return cached; }

            var page = await session.FetchPage(postUri, cancellationToken);
            if (string.IsNullOrWhiteSpace(page)) { return null; }

            // the post page embeds the player as <iframe src="//api.datavex.ws/embed/...">;
            // the id is read from the element src attributes, the raw page text is the fallback
            var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(page);
            var embedId = doc.QuerySelectorAll("[src]")
                .Select(x => Regex.Match(x.GetAttribute("src") ?? "", "//api\\.(?:datavex|nextembed)\\.ws/embed/(?:movie|serial|embed)/(?<id>[0-9]+)", RegexOptions.IgnoreCase))
                .FirstOrDefault(m => m.Success)?.Groups["id"].Value
                ?? Regex.Match(page, "//api\\.(?:datavex|nextembed)\\.ws/embed/(?:movie|serial|embed)/(?<id>[0-9]+)", RegexOptions.IgnoreCase).Groups["id"].Value;
            if (string.IsNullOrEmpty(embedId)) {
                logger.LogWarning("LordFilm: no player embed found on {Post}", postUri);
                return null;
            }

            var embedUrl = "https://api.datavex.ws/embed/movie/" + embedId;
            var embedHtml = await session.Fetch(embedUrl, cancellationToken);
            if (string.IsNullOrWhiteSpace(embedHtml)) { return null; }

            var embed = await ParseEmbedAsync(embedHtml);
            if (embed == null) {
                logger.LogWarning("LordFilm: embed {EmbedUrl} has no sources", embedUrl);
                return null;
            }

            // only non-empty results are cached - an unavailable post must be retried
            cache.Set(ckEmbed, embed, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            return embed;
        }

        #region Embed parsing
        internal static async Task<LordFilmEmbed?> ParseEmbedAsync(string html) {
            if (string.IsNullOrEmpty(html)) { return null; }

            if (html.Contains("playlist:", StringComparison.Ordinal)) {
                var seasons = await ParseSeasonsAsync(html);
                if (seasons != null && seasons.Length > 0) {
                    return new LordFilmEmbed() { Seasons = seasons };
                }

                return null;
            }

            if (html.Contains("source:", StringComparison.Ordinal)) {
                return await ParseSourceAsync(html);
            }

            return null;
        }

        static async Task<LordFilmEmbed?> ParseSourceAsync(string html) {
            var start = html.IndexOf("source:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var src = ExtractBalanced(html, html.IndexOf('{', start), '{', '}') ?? html.Substring(start);

            var hls = MatchUrl(src, "hls");
            var dash = MatchUrl(src, "dasha") ?? MatchUrl(src, "dash");

            if (string.IsNullOrEmpty(hls) && string.IsNullOrEmpty(dash)) { return null; }

            return new LordFilmEmbed() {
                Movie = new LordFilmMovie() {
                    Hls = hls,
                    Dash = dash,
                    AudioNames = await ParseAudioNamesAsync(src),
                    Cc = await ParseCcAsync(src)
                }
            };
        }

        static async Task<LordFilmSeason[]?> ParseSeasonsAsync(string html) {
            var start = html.IndexOf("playlist:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var marker = html.IndexOf("seasons:", start, StringComparison.Ordinal);
            if (marker < 0) { return null; }

            var arr = ExtractBalanced(html, html.IndexOf('[', marker), '[', ']');
            if (string.IsNullOrEmpty(arr)) { return null; }

            NeSeason[]? root;
            try {
                root = await JsonSerializerExt.DeserializeAsync<NeSeason[]>(arr);
            } catch (JsonException) {
                return null;
            }

            if (root == null || root.Length == 0) { return null; }

            var seasons = new List<LordFilmSeason>();
            foreach (var group in root.Where(s => s != null).GroupBy(s => s.Season).OrderBy(x => x.Key)) {
                var episodes = new List<LordFilmEpisode>();
                var unique = new HashSet<string>();

                foreach (var ep in group.SelectMany(s => s.Episodes ?? [])) {
                    if (ep == null || string.IsNullOrWhiteSpace(ep.Episode)) { continue; }
                    if (!unique.Add(ep.Episode.Trim())) { continue; }

                    var hls = Clean(ep.Hls);
                    var dash = Clean(ep.Dasha) ?? Clean(ep.Dash);

                    if (string.IsNullOrEmpty(hls) && string.IsNullOrEmpty(dash)) { continue; }

                    episodes.Add(new LordFilmEpisode() {
                        Episode = ep.Episode.Trim(),
                        Hls = hls,
                        Dash = dash,
                        AudioNames = ep.Audio?.Names?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray(),
                        Cc = ParseCcList(ep.Cc),
                        Title = ep.Title
                    });
                }

                if (episodes.Count == 0) { continue; }

                episodes.Sort((a, b) => EpisodeNumber(a.Episode).CompareTo(EpisodeNumber(b.Episode)));

                seasons.Add(new LordFilmSeason() { Season = group.Key, Episodes = episodes.ToArray() });
            }

            return seasons.Count > 0 ? seasons.ToArray() : null;
        }

        static int EpisodeNumber(string episode) {
            return int.TryParse(Regex.Match(episode ?? string.Empty, "[0-9]+").Value, out var n) ? n : 0;
        }

        static async Task<string[]?> ParseAudioNamesAsync(string block) {
            var start = block.IndexOf("audio:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var obj = ExtractBalanced(block, block.IndexOf('{', start), '{', '}');
            if (string.IsNullOrEmpty(obj)) { return null; }

            NeAudio? audio;
            try {
                audio = await JsonSerializerExt.DeserializeAsync<NeAudio>(obj);
            } catch (JsonException) {
                return null;
            }

            if (audio?.Names == null || audio.Names.Length == 0) { return null; }

            var names = audio.Names.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray();
            return names.Length > 0 ? names : null;
        }

        static async Task<LordFilmCc[]?> ParseCcAsync(string block) {
            var start = block.IndexOf("cc:", StringComparison.Ordinal);
            if (start < 0) { return null; }

            var arr = ExtractBalanced(block, block.IndexOf('[', start), '[', ']');
            if (string.IsNullOrEmpty(arr)) { return null; }

            NeCc[]? cc;
            try {
                cc = await JsonSerializerExt.DeserializeAsync<NeCc[]>(arr);
            } catch (JsonException) {
                return null;
            }

            return ParseCcList(cc);
        }

        static LordFilmCc[]? ParseCcList(NeCc[]? cc) {
            if (cc == null || cc.Length == 0) { return null; }

            var list = cc
                .Where(x => !string.IsNullOrEmpty(x?.Url) && !string.IsNullOrEmpty(x?.Name))
                .Select(x => new LordFilmCc() { Url = Clean(x.Url) ?? string.Empty, Name = System.Net.WebUtility.HtmlDecode(x.Name!).Trim() })
                .ToArray();

            return list.Length > 0 ? list : null;
        }

        static string? MatchUrl(string block, string key) {
            var m = Regex.Match(block, key + ":\\s*\"(https?://[^\"]+)\"", RegexOptions.IgnoreCase);
            return m.Success ? Clean(m.Groups[1].Value) : null;
        }

        // extracts the balanced {..}/[..] block starting at start, string-literal aware
        internal static string? ExtractBalanced(string text, int start, char open, char close) {
            if (string.IsNullOrEmpty(text) || start < 0 || start >= text.Length || text[start] != open) { return null; }

            var depth = 0;
            var inString = false;
            var escape = false;

            for (var i = start; i < text.Length; i++) {
                var c = text[i];

                if (inString) {
                    if (escape) { escape = false; }
                    else if (c == '\\') { escape = true; }
                    else if (c == '"') { inString = false; }
                    continue;
                }

                if (c == '"') { inString = true; }
                else if (c == open) { depth++; }
                else if (c == close) {
                    depth--;
                    if (depth == 0) { return text.Substring(start, i - start + 1); }
                }
            }

            return null;
        }

        static string? Clean(string? str) {
            if (string.IsNullOrEmpty(str)) { return null; }

            return str.Replace("\\u0026", "&").Replace("&amp;", "&").Replace("\\/", "/");
        }
        #endregion

        #region Search parsing
        internal static LordFilmSearchItem[] ParseSearch(string html) {
            var items = new List<LordFilmSearchItem>();
            if (string.IsNullOrEmpty(html)) { return items.ToArray(); }

            var doc = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(html);
            foreach (var item in doc.QuerySelectorAll("div.th-item")) {
                var href = item.QuerySelector("[class^='th-in'][href]")?.GetAttribute("href");
                if (string.IsNullOrWhiteSpace(href) || !href.StartsWith("http", StringComparison.OrdinalIgnoreCase)) { continue; }

                var name = item.QuerySelector(".th-title")?.TextContent ?? "";
                var year = item.QuerySelector(".th-series")?.TextContent ?? "";

                items.Add(new LordFilmSearchItem() {
                    Uri = href,
                    Name = name.Trim(),
                    Year = year.Trim()
                });
            }

            return items.ToArray();
        }
        #endregion

        // the hls master is a multi-quality playlist - its highest RESOLUTION is the stream's
        // quality. the cdn binds segments to the fetching ip, so the master is read through
        // the same server that will serve the playback (the /stream/proxy path)
        async Task<int> ProbeQualityAsync(string masterUrl, CancellationToken cancellationToken) {
            var master = await session.Fetch(masterUrl, cancellationToken);
            if (string.IsNullOrWhiteSpace(master)) { return 0; }

            var height = 0;
            foreach (Match m in Regex.Matches(master, "RESOLUTION=[0-9]+x(?<height>[0-9]+)")) {
                if (int.TryParse(m.Groups["height"].Value, out var h) && h > height) { height = h; }
            }

            return height;
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: lordfilm streams are fetched via /stream/proxy
            throw new NotSupportedException("LordFilmCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }

        #region IProxifiedMediaProvider
        // the interkh cdn hosts rotate (hye1eaipby4w / fzbvbmcbajbbbb / x-bc...) - match the zone
        public bool CanHandleUri(string uri) {
            return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
                && parsed.Host.EndsWith(".interkh.com", StringComparison.OrdinalIgnoreCase);
        }

        public string ToAbsoluteUri(string baseUri, string relativeUri) {
            return new Uri(new Uri(baseUri), relativeUri).ToString();
        }

        // the master repeats every audio rendition once per mirror group (audio0 /
        // failover-audio-0) and repeats each variant per mirror - collapse to the first
        // group and the first variant per resolution so players don't flatten duplicates.
        // the same-language renditions (rus0..rus4) are distinct dubs, so keep them all
        public string? PostProcessPlaylist(string playlist) {
            return PlaylistRewriter.CollapseDuplicateAudioGroups(playlist);
        }
        #endregion
    }
}