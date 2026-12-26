using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.CdnMovies.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.CdnMovies {
    // CdnMovies (cdnmovies.net) - ru videobalanser. The v1 api (api.cdnmovies.net) is clean,
    // but the player chain sits behind cloudflare: the iframe_src host ({tenant}.cdnmovies-
    // stream.online) only answers its /content/{id}/iframe route with the api token appended
    // (?token=...) and the cdnmovies.net referer (without them: 404), and the whole zone is
    // ip-walled from some networks. The player page carries the file list as a Playerjs config
    // (file: '#2<base64>'): the payload is base64 of the seasons/episodes json with the first
    // three chars clipped and five "//"+base64(trash-token) decoys interleaved (the lampa
    // scheme - the trash tokens rotate now and then, the current set is hardcoded below).
    // The decoded json: serials are [{title:"N season", folder:[{title:"N episode",
    // folder:[{title:<voice>, file:<playlist>, subtitle}]}]}], movies are [{title:<voice>,
    // file:<playlist>}] - one voice per translation_id, the whole tree in a single page.
    // The playlist is "[240p]<url>.mp4:hls:manifest[-v1-a2].m3u8,[360p]..." - the mp4 url is
    // the part up to and including .mp4. The cdn hosts rotate (satdb.online is nxdomain since
    // ~2026-12), so the urls are emitted as-is through /stream/proxy.
    // The player zone's cloudflare waf fingerprints the .net schannel/openssl clienthello and
    // answers 403 "sorry, you have been blocked" while curl's passes - so requests go through
    // curl.exe when it is installed (the docker image carries it), with the plain http client
    // as the fallback.
    class CdnMoviesCdnProvider : MediaProviderBase, IMediaProvider {
        const string imdbPrefix = "tt";
        const string kpPrefix = "kp";

        // api token from the balanser cabinet (inventory 2026-12); also unlocks the player route
        const string ApiToken = "093a4598b4a9dc8ccaee9ccb9f0a9f94";

        const string apiContentsUri = "https://api.cdnmovies.net/v1/contents?token=[token]&[field]=[id]";

        // decoy tokens of the current player encoding (nb557/online_mod, 2026-12): the blob
        // interleaves "//" + base64(token) runs that must be stripped before decoding
        static readonly string[] TrashTokens = [
            "wNp2wBTNcPRQvTC0_CpxCsq_8T1u9Q",
            "md-Od2G9RWOgSa5HoBSSbWrCyIqQyY",
            "kzuOYQqB_QSOL-xzN_Kz3kkgkHhHit",
            "6-xQWMh7ertLp8t_M9huUDk1M0VrYJ",
            "RyTwtf15_GLEsXxnpU4Ljjd0ReY-VH"
        ];

        const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64; rv:142.0) Gecko/20100101 Firefox/142.0";

        readonly string CACHE_KEY_CONTENT;
        readonly string CACHE_KEY_STREAMS;

        // null = not probed yet, false = curl is missing (fall back to the http client)
        bool? curlAvailable;

        readonly ILogger<CdnMoviesCdnProvider> logger;

        public override string ServiceName {
            get { return "CdnMovies"; }
        }

        public CdnMoviesCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<CdnMoviesCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;

            CACHE_KEY_CONTENT = $"{ServiceName}:CONTENT:[id]";
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[t]:[se]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(imdbPrefix) || id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var content = await GetContentAsync(id, cancellationToken);
            if (content == null || string.IsNullOrWhiteSpace(content.IframeSrc)) { return []; }

            var translation = PickTranslation(content);
            if (translation == null) { return []; }

            // the player route 404s without the token param; the referer is required too
            var playerUrl = $"{content.IframeSrc}?translation_id={translation.Id}&token={ApiToken}";

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[t]", translation.Id.ToString())
                .Replace("[se]", seKey);
            var cachedStreams = cache.Get<MediaStream[]>(ckStreams);
            if (cachedStreams != null) { return cachedStreams; }

            var html = await FetchAsync(playerUrl, "https://cdnmovies.net/", cancellationToken);
            if (string.IsNullOrWhiteSpace(html)) { return []; }

            var files = ParsePlayerFiles(html, season, episode);
            if (files.Count == 0) {
                logger.LogWarning("CdnMovies: no files parsed from the player page for {Id} ({PlayerUrl})", id, playerUrl);
                return [];
            }

            var results = new List<MediaStream>();
            foreach (var file in files) {
                AddStreams(results, file, translation, content, season, episode);
            }

            if (results.Count == 0) { return []; }

            // one stream per translation - every file carries the same translation, so the
            // highest quality across all of them is the only one exposed
            var streamsArray = new[] { results.OrderByDescending(x => x.Quality).ThenBy(x => x.Url).First() };
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        // the api search answers by imdb_id or kinopoisk_id; several entries can come back for
        // one id (remakes) - prefer the exact id match
        async Task<CdnMoviesContent?> GetContentAsync(string id, CancellationToken cancellationToken) {
            var ckContent = CACHE_KEY_CONTENT.Replace("[id]", id);
            var cached = cache.Get<CdnMoviesContent>(ckContent);
            // an empty Id is the negative-cache sentinel (MemoryCache never reports null hits)
            if (cached != null && !string.IsNullOrWhiteSpace(cached.Id)) { return cached; }
            if (cached != null) { return null; }

            CdnMoviesContent? content;
            {
                var field = id.StartsWith(imdbPrefix) ? "imdb_id" : "kinopoisk_id";
                var apiId = id.StartsWith(kpPrefix) ? id.Substring(kpPrefix.Length) : id;
                var uri = apiContentsUri
                    .Replace("[token]", ApiToken)
                    .Replace("[field]", field)
                    .Replace("[id]", apiId);

                var json = await FetchAsync(uri, null, cancellationToken);
                CdnMoviesSearchResponse? searchResponse = null;
                if (!string.IsNullOrWhiteSpace(json) && json.TrimStart().StartsWith('{')) {
                    try {
                        searchResponse = await JsonSerializerExt.DeserializeAsync<CdnMoviesSearchResponse>(json);
                    } catch (JsonException) {
                        // error pages from the api come back as html - treat as a failure
                    }
                }

                if (searchResponse == null) {
                    // negative cache - avoid hammering the api on repeated failures
                    cache.Set(ckContent, new CdnMoviesContent(), new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                    logger.LogWarning("CdnMovies: content search for {Id} failed", id);
                    return null;
                }

                long.TryParse(apiId, out var kpId);
                content = searchResponse.Data?.FirstOrDefault(x =>
                    (field == "imdb_id" && x.ImdbId == id) ||
                    (field == "kinopoisk_id" && x.KinopoiskId == kpId))
                    ?? searchResponse.Data?.FirstOrDefault();

                if (content == null) {
                    cache.Set(ckContent, new CdnMoviesContent(), new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                    logger.LogWarning("CdnMovies: no content found for {Id}", id);
                    return null;
                }

                cache.Set(ckContent, content, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
            }

            return content;
        }

        // prefer the russian dub: full dub > two-voice > one-voice/author > everything else;
        // the player is queried per translation, so only one voice's files come back
        static CdnMoviesTranslation? PickTranslation(CdnMoviesContent content) {
            var translations = content.Translations;
            if (translations == null || translations.Length == 0) { return null; }

            static int Score(CdnMoviesTranslation t) {
                var name = (t.Name ?? "") + " " + (t.FormatName ?? "");
                if (name.Contains("дублирован", StringComparison.OrdinalIgnoreCase)) { return 40; }
                if (name.Contains("двухголос", StringComparison.OrdinalIgnoreCase)) { return 30; }
                if (name.Contains("одноголос", StringComparison.OrdinalIgnoreCase) || name.Contains("авторск", StringComparison.OrdinalIgnoreCase)) { return 20; }
                if (name.Contains("оригинал", StringComparison.OrdinalIgnoreCase) || name.Contains("original", StringComparison.OrdinalIgnoreCase)) { return -10; }
                return 0;
            }

            return translations.OrderByDescending(Score).First();
        }

        // fetches a url through curl.exe (the cf waf lets curl's clienthello through and
        // blocks the .net one); returns null when curl is missing, in which case the plain
        // http client takes over - the player route answers with the cf 404 shell unless
        // the embed referer is present, so it is passed along
        async Task<string?> FetchAsync(string url, string? referer, CancellationToken cancellationToken) {
            if (curlAvailable != false) {
                var fromCurl = await CurlGetAsync(url, referer, cancellationToken);
                if (fromCurl != null) { return fromCurl; }
                curlAvailable = false;
                logger.LogInformation("CdnMovies: curl not available, falling back to the http client");
            }

            var client = GetHttpClient();
            if (referer != null) {
                client.DefaultRequestHeaders.Referrer = new Uri(referer);
            }

            using var response = await client.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode) {
                logger.LogWarning("CdnMovies: fetch failed ({StatusCode}) for {Url}", response.StatusCode, url);
                return null;
            }

            return await response.Content.ReadAsStringAsync(cancellationToken);
        }

        // null when curl is not installed (the caller then falls back); the body as-is
        // otherwise - curl -s exits 0 even on http errors, so a cf block page comes back
        // as its html and fails parsing downstream
        async Task<string?> CurlGetAsync(string url, string? referer, CancellationToken cancellationToken) {
            var psi = new ProcessStartInfo() {
                FileName = OperatingSystem.IsWindows() ? "curl.exe" : "curl",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("-L");
            psi.ArgumentList.Add("--max-time");
            psi.ArgumentList.Add("30");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add("Accept: */*");
            psi.ArgumentList.Add("-H");
            psi.ArgumentList.Add($"User-Agent: {BrowserUserAgent}");
            if (referer != null) {
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add($"Referer: {referer}");
            }
            psi.ArgumentList.Add(url);

            try {
                using var proc = Process.Start(psi);
                if (proc == null) { return null; }
                var output = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
                await proc.WaitForExitAsync(cancellationToken);
                return output;
            } catch (Exception e) when (e is Win32Exception or InvalidOperationException) {
                return null;
            }
        }

        // player page -> (title, file) entries. Two shapes are tried in order:
        // 1. Playerjs config: file: '#2<encoded json>' - serials: seasons->episodes->voices,
        //    movies: voices directly
        // 2. last resort: every mp4/m3u8 url in the page
        static List<CdnMoviesPlayerFile> ParsePlayerFiles(string html, int? season, int? episode) {
            // 1. playerjs file blob
            var fileMatch = Regex.Match(html, "file:\\s*'#2(?<file>[^']+)'");
            if (fileMatch.Success) {
                var decoded = DecodeFileValue(fileMatch.Groups["file"].Value);
                if (!string.IsNullOrWhiteSpace(decoded)) {
                    var fromBlob = ParseBlob(decoded, season, episode);
                    if (fromBlob.Count > 0) { return fromBlob; }
                }
            }

            // 2. raw urls
            return Regex.Matches(html, "https?://[^\"'\\s<>]+?\\.(?:mp4|m3u8)")
                .Select(m => new CdnMoviesPlayerFile() { File = m.Value })
                .ToList();
        }

        // decodes the seasons/episodes/voices json into flat file entries. serial: seasons[].folder[]
        // (episodes).folder[] (voices with files); movie: folder[] directly on the root items.
        static List<CdnMoviesPlayerFile> ParseBlob(string json, int? season, int? episode) {
            var results = new List<CdnMoviesPlayerFile>();

            JsonDocument doc;
            try {
                doc = JsonDocument.Parse(json);
            } catch (JsonException) {
                return results;
            }

            using (doc) {
                if (doc.RootElement.ValueKind != JsonValueKind.Array) { return results; }

                var items = doc.RootElement.EnumerateArray().ToList();
                if (items.Count == 0) { return results; }

                if (items[0].TryGetProperty("folder", out _)) {
                    // serial: pick the season (by number from the title, else the first one)
                    var seasonItems = items;
                    if (season.HasValue) {
                        seasonItems = items.Where(x => ExtractNumber(x.TryGetProperty("title", out var t) ? t.GetString() : null) == season.Value).DefaultIfEmpty(items[0]).ToList();
                    }

                    foreach (var seasonItem in seasonItems) {
                        var episodes = seasonItem.TryGetProperty("folder", out var epFolder) && epFolder.ValueKind == JsonValueKind.Array
                            ? epFolder.EnumerateArray().ToList()
                            : [];

                        if (episode.HasValue) {
                            episodes = episodes.Where(x => ExtractNumber(x.TryGetProperty("title", out var t) ? t.GetString() : null) == episode.Value).DefaultIfEmpty(episodes.FirstOrDefault()).Where(x => x.ValueKind != JsonValueKind.Undefined).ToList();
                        }

                        foreach (var ep in episodes) {
                            if (ep.ValueKind != JsonValueKind.Object || !ep.TryGetProperty("folder", out var voiceFolder) || voiceFolder.ValueKind != JsonValueKind.Array) { continue; }

                            foreach (var voice in voiceFolder.EnumerateArray()) {
                                if (voice.ValueKind != JsonValueKind.Object) { continue; }
                                results.Add(ToPlayerFile(voice));
                            }
                        }
                    }
                } else {
                    // movie: the root items are the voice files
                    foreach (var item in items) {
                        if (item.ValueKind == JsonValueKind.Object) {
                            results.Add(ToPlayerFile(item));
                        }
                    }
                }
            }

            return results.Where(x => !string.IsNullOrWhiteSpace(x.File)).ToList();
        }

        static CdnMoviesPlayerFile ToPlayerFile(JsonElement element) {
            return new CdnMoviesPlayerFile() {
                Title = element.TryGetProperty("title", out var title) ? title.GetString() : null,
                File = element.TryGetProperty("file", out var file) ? file.GetString() : null,
                Subtitle = element.TryGetProperty("subtitle", out var subtitle) ? subtitle.GetString() : null
            };
        }

        // the file value is "#2" + base64 payload with interleaved "//"+base64(trash) decoys.
        // strip the 2-char prefix and the decoys, then base64-decode: the payload carries the
        // json's first three chars clipped ("[{\"title\"... -> "title\"..."), with up to a few
        // leading junk chars shifting the alignment - try short front drops until it parses.
        // returns null when the value is not decodable
        static string? DecodeFileValue(string value) {
            // the caller's regex already ate the "#2" marker - strip it when present
            var x = value.StartsWith('#') ? value.Substring(2) : value;
            foreach (var trash in TrashTokens) {
                var decoy = "//" + Convert.ToBase64String(Encoding.UTF8.GetBytes(trash));
                int idx;
                while ((idx = x.IndexOf(decoy, StringComparison.Ordinal)) >= 0) {
                    x = x.Remove(idx, decoy.Length);
                }
            }

            var core = x.TrimEnd('=');
            for (var drop = 0; drop <= 3; drop++) {
                var b64 = core.Substring(drop);
                switch (b64.Length % 4) {
                    case 1: continue;
                    case 2: b64 += "=="; break;
                    case 3: b64 += "="; break;
                }

                string decoded;
                try {
                    decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                } catch (FormatException) {
                    continue;
                }

                // the clipped json root: "[{" is missing from the payload
                if (!decoded.StartsWith('[') && !decoded.StartsWith('{')) {
                    decoded = "[{" + decoded;
                }

                try {
                    using var doc = JsonDocument.Parse(decoded);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 0) {
                        return decoded;
                    }
                } catch (JsonException) {
                    // not the right drop - try the next one
                }
            }

            return null;
        }

        // "1 сезон"/"1 season" -> 1, "Серия 12"/"12 episode" -> 12; null when no number
        static int? ExtractNumber(string? title) {
            if (string.IsNullOrWhiteSpace(title)) { return null; }
            var match = Regex.Match(title, "(?<num>[0-9]+)");
            return match.Success ? int.Parse(match.Groups["num"].Value) : null;
        }

        void AddStreams(List<MediaStream> streams, CdnMoviesPlayerFile file, CdnMoviesTranslation translation, CdnMoviesContent content, int? season, int? episode) {
            var title = season.HasValue
                ? $"S{season} E{episode}"
                : content.RuTitle ?? content.OrigTitle ?? translation.Name;

            // the file is a quality playlist: "[240p]<url>.mp4:hls:manifest[-v1-a2].m3u8,[360p]..."
            var playlistMatch = Regex.Matches(file.File!, "\\[(?<quality>[0-9]+)p\\](?<url>[^,]+)");
            if (playlistMatch.Count > 0) {
                // one tier per file - the playlist is the same file at several resolutions,
                // so only its highest quality is exposed
                var best = playlistMatch
                    .Select(m => (Quality: int.Parse(m.Groups["quality"].Value), Url: m.Groups["url"].Value))
                    .OrderByDescending(x => x.Quality)
                    .First();
                var url = best.Url;
                // the player directive suffix (:hls:manifest...) trails the real mp4 url
                var mp4Index = url.LastIndexOf(".mp4", StringComparison.OrdinalIgnoreCase);
                if (mp4Index >= 0) {
                    url = url.Substring(0, mp4Index + 4);
                }

                streams.Add(BuildStream(url, title, translation, best.Quality));
            } else if (Uri.TryCreate(file.File!, UriKind.Absolute, out var parsed)) {
                // plain url (no playlist) - a single unknown-quality stream
                streams.Add(BuildStream(file.File!, title, translation, 0));
            }

            // "[RU]url,[EN]url" subtitle entries
            if (!string.IsNullOrWhiteSpace(file.Subtitle)) {
                var subtitles = file.Subtitle!
                    .Split(',')
                    .Select(x => x.Trim())
                    .Where(x => x.Contains(']') && x.IndexOf(']') < x.Length - 1)
                    .Select(x => new Subtitles() {
                        Lang = x.Substring(1, x.IndexOf(']') - 1),
                        Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(x.Substring(x.IndexOf(']') + 1)))
                    })
                    .ToArray();
                if (subtitles.Length > 0 && streams.Count > 0) {
                    streams[streams.Count - 1].Subtitles = subtitles;
                }
            }
        }

        MediaStream BuildStream(string url, string? title, CdnMoviesTranslation translation, int quality) {
            return new MediaStream() {
                ProviderName = ServiceName,
                CdnName = ServiceName.ToLowerInvariant(),
                Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                Title = title,
                Translation = translation.Name,
                Quality = quality,
                // the player zone is cloudflare-walled from some networks - fetch via the proxy
                Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url))
            };
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: cdnmovies streams go through /stream/proxy
            throw new NotSupportedException("CdnMoviesCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }
    }
}