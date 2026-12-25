using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Cdp;
using Void.EXStremio.Web.Providers.Media.AllohaTv.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.AllohaTv {
    public class AllohaTvConfig {
        public const string CONFIG_API_KEY = "ALLOHA_API_KEY";

        public string ApiKey { get; }

        public AllohaTvConfig(string apiKey) {
            ApiKey = apiKey;
        }
    }

    class AllohaTvCdnProvider : MediaProviderBase, IKinopoiskIdProvider, IMediaProvider {
        const string PREFIX = "kp";

        // apbugall v2 bearer - authorizes the search api, the player page and the edge cdn
        const string ApBugAllBearer = "22c8122334d050de1bfc97bd08aa5e";
        // static bearer sent as the "Authorizations" header on every edge request
        const string EdgeGuard = "pXzvbyDGLYyB6VkwsWZDv3iMKZtsXNzpzRyxZUcsKHXxsSeaYakbo3hw9mBFRc5VQTpqAX6BW8aDEqyLaHYcXSQiV6KHYTVTK6MYRphNAy5sBjtrevqkDzKmLqNdfMZGEU9NELjmtKfZy3RNGzCd767sNh1mXEj4tCcvqndHtzmwAbZNkhm4ghDEasodotMBewypNQ56uotJAQGX11csfeRfBAPk8DcUWWkkqzxca8vbnEw12vUFbBzT6hz8ZB3F3dzUhUXoL2cr1WM1bXQArRCS1MUNMz3X5WDMMQoZKxj2AMTRqp7QQX4dDB9B7VzEZTmyFULhm1AcHHMkoMvSVvKYoBoAKLycYAgMHeD4ECJcGEAGpnkJhrV57zQ7";
        // per-host Borth query prefix (player.reloadManifestQuery.query). the player bundle is
        // shared across hosts, so the query is a server-computed per-host secret - map the known
        // Alloha player hosts; unknown hosts fall through to the CDP capture path.
        static readonly Dictionary<string, string> BorthQueries = new(StringComparer.OrdinalIgnoreCase) {
            ["torso-as.stloadi.live"] = "16d16ec11725e25104c9bf39f13f3af6159c03a8ded94487f7ea1810bd34cf9a",
            ["aport-as.allarknow.online"] = "2a3347bd44db7621abe79c804d2b5aaef9f5020da815c1a3fb6b2203641ff19e",
        };
        // composed gE/gg/gz char permutation for the 88-char meta blob; wire[i] = g2[Sigma[i]]
        internal static readonly int[] Sigma = {35,61,23,7,87,62,36,47,86,63,2,19,84,64,37,48,85,65,13,8,80,66,38,49,81,67,3,16,82,68,39,50,83,69,18,9,72,70,40,51,73,71,4,22,74,24,41,52,75,25,14,10,76,26,42,53,77,27,5,17,78,28,43,54,79,29,21,11,56,30,44,55,57,31,6,20,58,32,45,0,59,33,15,12,60,34,46,1};
        // the signed ts inside the blob is (now - 86393); _ref uses the un-offset now
        internal const long TsOffset = 86393;

        const string baseSearchUri = "https://api.alloha.tv/?token=[token]&imdb=[id]";
        const string baseSearchV2Uri = "https://apbugall.org/v2/movies/search?kp=[id]";
        const string basePlayerUri = "https://torso-as.stloadi.live/?token_movie=[token_movie]&translation=[translation]&token=[token]";
        const string PlayerOrigin = "https://torso-as.stloadi.live";

        readonly string CACHE_KEY_API_SEARCH;
        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_PLAYLIST;

        readonly AllohaTvConfig config;
        readonly ILogger<AllohaTvCdnProvider> logger;
        readonly SharedCdpBrowser cdpBrowser;

        public override string ServiceName {
            get { return "AllohaTv"; }
        }

        public AllohaTvCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, AllohaTvConfig config, SharedCdpBrowser cdpBrowser, ILogger<AllohaTvCdnProvider> logger) : base(httpClientFactory, cache) {
            this.config = config;
            this.logger = logger;
            this.cdpBrowser = cdpBrowser;

            CACHE_KEY_API_SEARCH = $"{ServiceName}:API:SEARCH:KP:[id]";
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[translation]:[se]";
            CACHE_KEY_PLAYLIST = $"{ServiceName}:PLAYLIST:[uri]:[quality]";
        }

        #region IKinopoiskIdProvider
        public async Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default) {
            { var client = GetHttpClient();
                var uriString = baseSearchUri
                                    .Replace("[token]", config.ApiKey)
                                    .Replace("[id]", imdbId);

                using var response = await client.GetAsync(uriString, cancellationToken);
                if (!response.IsSuccessStatusCode) {
                    logger.LogWarning("AllohaTv: search failed for {ImdbId}: {StatusCode}", imdbId, response.StatusCode);
                    return null;
                }

                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                var searchResponse = await JsonSerializerExt.DeserializeAsync<AllohaTvSearchResponse>(json);

                var kpId = searchResponse?.Data?.KpId?.ToString();
                return string.IsNullOrWhiteSpace(kpId) ? null : PREFIX + kpId;
            }
        }
        #endregion

        #region IMediaProvider
        public bool CanGetStreams(string id) {
            return id.StartsWith(PREFIX);
        }

        public bool CanGetMedia(MediaLink link) {
            if (link.SourceType.ToUpperInvariant() != ServiceName.ToUpperInvariant()) { return false; }
            if (!link.IsPlaylist()) { return false; }

            return true;
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            if (id.StartsWith(PREFIX)) { id = id.Substring(PREFIX.Length); }

            var ckSearch = CACHE_KEY_API_SEARCH.Replace("[id]", id);
            var searchResponse = cache.Get<AllohaTvSearchV2Response>(ckSearch);
            if (searchResponse == null) {
                { var client = GetHttpClient();
                    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApBugAllBearer);

                    var uriString = baseSearchV2Uri.Replace("[id]", id);
                    searchResponse = await client.GetFromJsonAsync<AllohaTvSearchV2Response>(uriString, cancellationToken);
                    if (searchResponse?.Data == null) { return []; }

                    cache.Set(ckSearch, searchResponse, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Search });
                }
            }

            // the null check above covers both the fresh-fetch and the cache-hit path
            var data = searchResponse.Data!;
            string playerUrl, bodyToken;
            string? translationName;
            long translationId;

            if (season.HasValue) {
                // serial: seasons[].episodes[].translations[]; the episode translation iframe is
                // the fully-parameterized player url (token_movie/token/season/episode/translation)
                var seasonData = data.Seasons?.FirstOrDefault(x => x.Season == season.Value);
                if (seasonData == null) { return []; }
                var episodeData = seasonData.Episodes?.FirstOrDefault(x => x.Episode == episode);
                if (episodeData == null) { return []; }
                var translation = episodeData.Translations?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Iframe));
                if (translation == null) { return []; }

                // the filter above guarantees a non-blank iframe
                playerUrl = translation.Iframe!;
                translationName = translation.Name;
                translationId = translation.Id;
                // the serial player takes the apbugall bearer as its token param (movies use the api key)
                bodyToken = ApBugAllBearer;
            } else {
                var movieTranslation = data.Translations?.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.Iframe));
                if (movieTranslation == null) { return []; }

                playerUrl = basePlayerUri
                    .Replace("[token_movie]", data.Token)
                    .Replace("[translation]", movieTranslation.Id.ToString())
                    .Replace("[token]", config.ApiKey);
                translationName = movieTranslation.Name;
                translationId = movieTranslation.Id;
                bodyToken = config.ApiKey;
            }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS
                .Replace("[id]", id)
                .Replace("[translation]", translationId.ToString())
                .Replace("[se]", seKey);
            var mediaStreams = cache.Get<MediaStream[]>(ckStreams);
            if (mediaStreams != null) { return mediaStreams; }

            // fully programmatic: the signed blob (X|ts|sig) is server-rendered into the player
            // page as <meta name="viewporti">; undo the player's char shuffle to get the Borth
            // header and POST /bnsi directly. Angie only serves it over http2 (http1.1 -> 404).
            var borthQuery = BorthQueries.TryGetValue(new Uri(playerUrl).Host, out var q) ? q : null;
            var bnsiJson = await GetBnsiJsonAsync(playerUrl, borthQuery, bodyToken, cancellationToken);
            if (bnsiJson == null) {
                // fallback: drive a headless browser and capture the player's /bnsi request. the
                // player's own xhr 404s (the page config blob it signs with is stale/wrong-host),
                // so only the request is useful: its Borth header carries the per-host prefix for
                // hosts we don't know - replay the request programmatically with a fresh
                // viewporti blob and that prefix
                await using var cdp = await AllohaCdpClient.LaunchAsync(cdpBrowser, playerUrl, ApBugAllBearer, cancellationToken);
                if (cdp == null) { return []; }

                var reqLine = "";
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
                while (DateTime.UtcNow < deadline && string.IsNullOrWhiteSpace(reqLine)) {
                    await Task.Delay(1500, cancellationToken);
                    reqLine = await cdp.GetBnsiRequestAsync();
                }
                if (string.IsNullOrWhiteSpace(reqLine)) {
                    logger.LogWarning("[ALLOHA] cdp: player never fired a /bnsi request");
                    return [];
                }

                var capturedPrefix = "";
                try {
                    var hdrStart = reqLine.IndexOf(" HDR ", StringComparison.Ordinal);
                    var bodyStart = reqLine.IndexOf(" BODY ", StringComparison.Ordinal);
                    using var hdrDoc = System.Text.Json.JsonDocument.Parse(reqLine.Substring(hdrStart + 5, bodyStart - hdrStart - 5));
                    var borth = hdrDoc.RootElement.GetProperty("Borth").GetString()!;
                    capturedPrefix = borth.Substring(0, borth.IndexOf('|'));
                } catch (Exception ex) {
                    logger.LogWarning(ex, "[ALLOHA] cdp: cannot parse the captured borth header");
                }
                if (string.IsNullOrEmpty(capturedPrefix)) { return []; }

                bnsiJson = await GetBnsiJsonAsync(playerUrl, capturedPrefix, bodyToken, cancellationToken);
                if (bnsiJson == null) { return []; }
            }

            logger.LogDebug("[ALLOHA] bnsi json head: {Head}", bnsiJson.Substring(0, Math.Min(500, bnsiJson.Length)));
            var bnsiResponse = await JsonSerializerExt.DeserializeAsync<AllohaTvBnsiResponse>(bnsiJson);

            // the edge validates Origin against the player host that issued the blob, so carry it
            // through the stream link (encoded as "{height}|{playerHost}")
            var playerHost = new Uri(playerUrl).Host;
            var results = new List<MediaStream>();
            foreach (var source in bnsiResponse?.HlsSource ?? []) {
                foreach (var (quality, blobUrlRaw) in source.Quality ?? new Dictionary<string, string>()) {
                    if (!int.TryParse(quality, out var qualityValue)) { continue; }

                    // the value may be "url1 or url2" (alternate edge); take the first
                    var blobUrl = blobUrlRaw.Contains(" or ") ? blobUrlRaw.Split(" or ")[0].Trim() : blobUrlRaw.Trim();
                    if (!Uri.TryCreate(blobUrl, UriKind.Absolute, out var parsed)) { continue; }

                    results.Add(new MediaStream() {
                        Name = $"[{ServiceName.ToUpperInvariant()}]\n[{qualityValue}p]",
                        Title = translationName,
                        ProviderName = ServiceName,
                        CdnName = ServiceName.ToLowerInvariant(),
                        Quality = qualityValue,
                        Translation = translationName,
                        Url = new MediaLink(parsed, ServiceName, MediaFormatType.HLS, $"{quality}|{playerHost}", MediaProxyType.Proxy).GetUri().ToString()
                    });
                }

                // the remaining sources are audio variants of the same video
                break;
            }

            mediaStreams = results.ToArray();
            cache.Set(ckStreams, mediaStreams, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Edge });

            return mediaStreams;
        }

        public async Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            var uri = link.SourceUri;
            var path = uri.AbsolutePath.ToLowerInvariant();

            // quality is encoded as "{height}|{playerHost}"; the edge requires the issuing player's origin
            var qParts = (link.Quality ?? "").Split('|');
            var qualityLabel = qParts[0];
            var qualityHost = qParts.Length > 1 ? qParts[1] : "";
            var origin = !string.IsNullOrWhiteSpace(qualityHost)
                ? $"https://{qualityHost}"
                : PlayerOrigin;
            // quality carried through rewritten variant/segment links (keeps the origin alive)
            var linkQuality = string.IsNullOrWhiteSpace(qualityHost) ? qualityLabel : $"{qualityLabel}|{qualityHost}";

            if (path.EndsWith(".m4s") || path.EndsWith(".ts") || path.EndsWith(".mp4")) {
                { var client = GetEdgeHttpClient(origin);
                    var message = new HttpRequestMessage(HttpMethod.Get, uri);
                    message.Headers.Add("Accepts-Controls", Guid.NewGuid().ToString("N"));
                    if (range != null) { message.Headers.Range = range; }

                    var response = await client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    response.EnsureSuccessStatusCode();

                    var contentType = path.EndsWith(".ts") ? "video/mp2t" : "video/mp4";

                    return new StreamMediaSource(contentType, await response.Content.ReadAsStreamAsync(), response.Content.Headers.ContentLength) {
                        AcceptRanges = response.Headers.AcceptRanges.Any() ? string.Join(", ", response.Headers.AcceptRanges) : null,
                        ContentRange = response.Content.Headers.ContentRange?.ToString()
                    };
                }
            }

            var ckPlaylist = CACHE_KEY_PLAYLIST
                .Replace("[uri]", uri.ToString())
                .Replace("[quality]", qualityLabel);
            var playlistBytes = cache.Get<byte[]>(ckPlaylist);
            if (playlistBytes != null) {
                return new PlaylistMediaSource(MediaMimeType.HLS, playlistBytes);
            }

            { var client = GetEdgeHttpClient(origin);
                var message = new HttpRequestMessage(HttpMethod.Get, uri);
                message.Headers.Add("Accepts-Controls", Guid.NewGuid().ToString("N"));

                // buffered read - the response can be disposed here (the segment path hands its
                // stream to the caller, which disposes it with the response body)
                using var response = await client.SendAsync(message, cancellationToken);
                response.EnsureSuccessStatusCode();
                var content = await response.Content.ReadAsStringAsync(cancellationToken);

                var isMaster = content.Contains("#EXT-X-STREAM-INF");
                var builder = new StringBuilder();
                var lines = content.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
                var currentQuality = qualityLabel;
                for (var i = 0; i < lines.Length; i++) {
                    var line = lines[i];
                    if (isMaster && line.StartsWith("#EXT-X-STREAM-INF")) {
                        var vres = Regex.Match(line, @"RESOLUTION=[0-9]+x(?<vres>[0-9]+)").Groups["vres"].Value;
                        if (!string.IsNullOrEmpty(vres)) { currentQuality = vres; }

                        builder.AppendLine(line);
                        continue;
                    }

                    var segQuality = string.IsNullOrWhiteSpace(qualityHost) ? currentQuality : $"{currentQuality}|{qualityHost}";
                    if (!line.StartsWith("#") && !string.IsNullOrWhiteSpace(line)) {
                        var segmentUri = new Uri(uri, line);
                        line = new MediaLink(segmentUri, ServiceName, MediaFormatType.HLS, segQuality, MediaProxyType.Proxy).GetUri().ToString();
                    } else if (line.StartsWith("#EXT-X-MAP:")) {
                        line = Regex.Replace(line, "URI=\"(?<uri>[^\"]+)\"", match => {
                            var segmentUri = new Uri(uri, match.Groups["uri"].Value);
                            return "URI=\"" + new MediaLink(segmentUri, ServiceName, MediaFormatType.HLS, segQuality, MediaProxyType.Proxy).GetUri() + "\"";
                        });
                    }

                    builder.AppendLine(line);
                }

                playlistBytes = Encoding.UTF8.GetBytes(builder.ToString());
                cache.Set(ckPlaylist, playlistBytes, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Edge });

                return new PlaylistMediaSource(MediaMimeType.HLS, playlistBytes);
            }
        }
        #endregion

        HttpClient GetEdgeHttpClient(string origin) {
            var client = GetHttpClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApBugAllBearer);
            client.DefaultRequestHeaders.Add("Authorizations", "Bearer " + EdgeGuard);
            client.DefaultRequestHeaders.Referrer = new Uri("https://alloha.tv/");
            // the edge validates Origin against the player host that issued the blob
            client.DefaultRequestHeaders.Add("Origin", origin);

            return client;
        }

        // fetches the player page, extracts the server-rendered signed blob and the file id,
        // rebuilds the Borth header and POSTs /bnsi. returns null on any failure (incl. unknown host).
        async Task<string?> GetBnsiJsonAsync(string playerUrl, string? borthQuery, string bodyToken, CancellationToken cancellationToken = default) {
            if (string.IsNullOrEmpty(borthQuery)) { return null; }
            try {
                // dedicated handler: winhttp (the factory default on windows) never negotiates h2
                // with angie, and angie 404s the player/bnsi endpoints over http1.1
                using var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
                using var client = new HttpClient(handler);
                client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) HeadlessChrome/159.0.0.0 Safari/537.36 Edg/159.0.0.0");
                client.DefaultRequestHeaders.Add("sec-ch-ua", "\"Microsoft Edge\";v=\"159\", \"Not/A)Brand\";v=\"8\", \"Chromium\";v=\"159\"");
                client.DefaultRequestHeaders.Add("sec-ch-ua-mobile", "?0");
                client.DefaultRequestHeaders.Add("sec-ch-ua-platform", "\"Windows\"");
                var playerUri = new Uri(playerUrl);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApBugAllBearer);
                client.DefaultRequestHeaders.Referrer = new Uri("https://alloha.tv/");
                // origin must match the player host (movies: torso-as, serials: aport-as) else the
                // borth middleware rejects with a 404
                client.DefaultRequestHeaders.Add("Origin", $"{playerUri.Scheme}://{playerUri.Host}");

                // the player page (angie gates http2 by tls fingerprint; force h2 per request)
                var pageRequest = new HttpRequestMessage(HttpMethod.Get, playerUrl);
                pageRequest.Version = HttpVersion.Version20;
                pageRequest.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                using var pageResponse = await client.SendAsync(pageRequest, cancellationToken);
                if (!pageResponse.IsSuccessStatusCode) {
                    logger.LogWarning("[ALLOHA] programmatic page failed: {StatusCode}", (int)pageResponse.StatusCode);
                    return null;
                }
                var html = await pageResponse.Content.ReadAsStringAsync();

                // signed blob: <meta name="viewporti" content="...88 chars...">
                var doc = await new AngleSharp.Html.Parser.HtmlParser().ParseDocumentAsync(html, cancellationToken);
                var meta = doc.QuerySelector("meta[name='viewporti']")
                    ?? doc.QuerySelectorAll("meta").FirstOrDefault(m => m.GetAttribute("content")?.Length == 88);
                if (meta == null) {
                    logger.LogWarning("[ALLOHA] programmatic: no viewporti meta, html len={HtmlLength}", html.Length);
                    return null;
                }
                var blob = meta.GetAttribute("content");
                if (string.IsNullOrEmpty(blob) || blob.Length != 88) {
                    logger.LogWarning("[ALLOHA] programmatic: bad blob len={BlobLength}", blob?.Length);
                    return null;
                }

                // file id: const fileList = JSON.parse('{"type":"movie","active":{"id":901105,...
                var fileMatch = Regex.Match(html, "\"active\":\\{\\s*\"id\":\\s*(\\d+)");
                if (!fileMatch.Success) {
                    logger.LogWarning("[ALLOHA] programmatic: no file id");
                    return null;
                }
                var fileId = fileMatch.Groups[1].Value;

                // undo the player's gE/gg/gz shuffle -> wire = X|ts|sig in base64url
                var wire = new StringBuilder(88);
                for (var i = 0; i < 88; i++) { wire.Append(blob[Sigma[i]]); }
                var wireStr = wire.ToString();

                var innerB64 = wireStr.Replace('-', '+').Replace('_', '/');
                switch (innerB64.Length % 4) {
                    case 2: innerB64 += "=="; break;
                    case 3: innerB64 += "="; break;
                }
                var inner = Encoding.UTF8.GetString(Convert.FromBase64String(innerB64));
                var parts = inner.Split('|');
                if (parts.Length != 3 || !long.TryParse(parts[1], out var ts)) { return null; }

                var now = ts + TsOffset;
                var lid = Guid.NewGuid().ToString("N").Substring(0, 16);
                var refB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("https://alloha.tv/"));
                var body = $"token={bodyToken}&av1=true&autoplay=0&_ref=s1.{now}.{lid}.{refB64}&lid={lid}&audio=&subtitle=";

                var bnsiRequest = new HttpRequestMessage(HttpMethod.Post, $"{playerUri.Scheme}://{playerUri.Host}/bnsi/movies/{fileId}");
                bnsiRequest.Version = HttpVersion.Version20;
                bnsiRequest.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
                bnsiRequest.Headers.Add("X-Requested-With", "XMLHttpRequest");
                bnsiRequest.Headers.Add("Accept", "*/*");
                bnsiRequest.Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded");
                bnsiRequest.Content.Headers.Add("Borth", $"{borthQuery}|{wireStr}");

                logger.LogDebug("[ALLOHA] prog POST fileId={FileId} inner={Inner} now={Now} lid={Lid}", fileId, inner, now, lid);

                using var bnsiResponse = await client.SendAsync(bnsiRequest, cancellationToken);
                if (!bnsiResponse.IsSuccessStatusCode) {
                    var errBody = await bnsiResponse.Content.ReadAsStringAsync();
                    logger.LogWarning("[ALLOHA] programmatic bnsi failed: {StatusCode} ver={Version} body={Body}", (int)bnsiResponse.StatusCode, bnsiResponse.Version, errBody.Substring(0, Math.Min(150, errBody.Length)));
                    return null;
                }

                return await bnsiResponse.Content.ReadAsStringAsync();
            } catch (Exception ex) {
                logger.LogError(ex, "[ALLOHA] programmatic bnsi error");
                return null;
            }
        }
    }
}