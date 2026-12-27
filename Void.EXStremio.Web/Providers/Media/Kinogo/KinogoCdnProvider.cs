using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers.Media.Kinogo.Models;
using Void.EXStremio.Web.Services;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Providers.Media.Kinogo {
    // Kinogo (kinogo.luxury DLE + cinemar.cc embed) - kp-native search, own cdn (host.cinemap.cc,
    // naked nginx, no token/ua gating), true 1080p ladder (240->1080) and up to 20 voice-overs per
    // title. imdb ids are not indexed by the dle search, so only kp ids are claimed (the aggregator
    // resolves tt -> kp before fanning out).
    //
    // chain: /search/{kp} -> film page -> cinemar embed -> inline Cinemar({file:"#2..."}) ->
    // decode the #2 payload (char(dm)-split chunk rotation + base64) -> POST /api/playlist/load
    // per item -> hls master. masters/segments are ip-agnostic and need no referer, so the streams
    // go through the generic /stream/proxy.
    class KinogoCdnProvider : MediaProviderBase, IMediaProvider, IProxifiedMediaProvider {
        const string kpPrefix = "kp";

        const string searchBaseUri = "https://kinogo.luxury/search/";
        const string embedApiUri = "https://cinemar.cc/api/playlist/load";
        const string embedOrigin = "https://cinemar.cc";

        readonly string CACHE_KEY_STREAMS;
        readonly string CACHE_KEY_EMPTY;

        readonly ILogger<KinogoCdnProvider> logger;

        public override string ServiceName {
            get { return "Kinogo"; }
        }

        public KinogoCdnProvider(IHttpClientFactory httpClientFactory, IMemoryCache cache, ILogger<KinogoCdnProvider> logger) : base(httpClientFactory, cache) {
            this.logger = logger;
            CACHE_KEY_STREAMS = $"{ServiceName}:STREAMS:[id]:[se]";
            CACHE_KEY_EMPTY = $"{ServiceName}:EMPTY:[id]";
        }

        public bool CanGetStreams(string id) {
            return id.StartsWith(kpPrefix);
        }

        public bool CanGetMedia(MediaLink link) {
            return false; // streams go through /stream/proxy
        }

        public async Task<MediaStream[]> GetStreams(string id, int? season = null, int? episode = null, ExtendedMeta? meta = null, CancellationToken cancellationToken = default) {
            var ckEmpty = CACHE_KEY_EMPTY.Replace("[id]", id);
            if (cache.Get<bool>(ckEmpty)) { return []; }

            var seKey = season.HasValue ? $"{season.Value}-{episode}" : "";
            var ckStreams = CACHE_KEY_STREAMS.Replace("[id]", id).Replace("[se]", seKey);
            var cached = cache.Get<MediaStream[]>(ckStreams);
            if (cached != null) { return cached; }

            var items = await FetchItemsAsync(id, cancellationToken);
            if (items == null || items.Length == 0) {
                cache.Set(ckEmpty, true, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Negative });
                return [];
            }

            // movie requests carry every voice-over; an explicit episode picks one entry
            var selected = episode.HasValue && episode.Value > 0 && episode.Value <= items.Length
                ? [items[episode.Value - 1]]
                : items;

            var streams = new List<MediaStream>();
            foreach (var item in selected) {
                if (string.IsNullOrWhiteSpace(item.Data)) { continue; }

                var playlist = await LoadPlaylistAsync(item, cancellationToken);
                if (playlist == null || string.IsNullOrWhiteSpace(playlist.File)) { continue; }

                var quality = await ProbeQualityAsync(playlist.File!, cancellationToken);
                streams.Add(new MediaStream() {
                    ProviderName = ServiceName,
                    CdnName = ServiceName.ToLowerInvariant(),
                    Name = quality > 0 ? $"[{ServiceName}]\n[{quality}p]" : $"[{ServiceName}]",
                    // the voice-over/episode title keeps same-quality streams distinguishable
                    Title = string.IsNullOrWhiteSpace(item.Title) ? meta?.Name : item.Title,
                    Translation = string.IsNullOrWhiteSpace(item.Title) ? null : item.Title,
                    Quality = quality,
                    Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(playlist.File!)),
                    Subtitles = BuildSubtitles(playlist.Subtitle)
                });
            }

            if (streams.Count == 0) { return []; }

            var streamsArray = streams.ToArray();
            cache.Set(ckStreams, streamsArray, new MemoryCacheEntryOptions { Size = CacheTtl.EntrySize, AbsoluteExpirationRelativeToNow = CacheTtl.Stream });
            return streamsArray;
        }

        // kinogo.luxury + cinemar.cc sit behind cloudflare, which 403s the .net tls clienthello
        // (ja3) regardless of ua/http version - curl's fingerprint passes, so the api steps shell
        // out to it. the cinemap.cc master/segments are naked nginx and stay on the http client.
        static readonly string curlExe = OperatingSystem.IsWindows() ? "curl.exe" : "curl";
        const string chromeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        async Task<(int Status, string Body)> CurlAsync(string url, string? referer = null, string? jsonBody = null, CancellationToken cancellationToken = default) {
            var psi = new ProcessStartInfo(curlExe) {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add("-S");
            psi.ArgumentList.Add("--max-time");
            psi.ArgumentList.Add("30");
            psi.ArgumentList.Add("-A");
            psi.ArgumentList.Add(chromeUa);
            // the status rides on the last line so the body can carry arbitrary newlines
            psi.ArgumentList.Add("-w");
            psi.ArgumentList.Add("\n%{http_code}");
            if (referer != null) {
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add($"Referer: {referer}");
            }
            if (jsonBody != null) {
                psi.ArgumentList.Add("-H");
                psi.ArgumentList.Add("Content-Type: application/json");
                psi.ArgumentList.Add("--data-raw");
                psi.ArgumentList.Add(jsonBody);
            }
            psi.ArgumentList.Add(url);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start curl");
            var output = await proc.StandardOutput.ReadToEndAsync(cancellationToken);
            await proc.WaitForExitAsync(cancellationToken);

            var newline = output.LastIndexOf('\n');
            var status = newline >= 0 && int.TryParse(output.AsSpan(newline + 1), out var code) ? code : 0;
            var body = newline >= 0 ? output[..newline] : output;
            return (status, body);
        }

        // /search/{kp} -> first film page -> cinemar embed -> decoded #2 payload
        async Task<KinogoItem[]?> FetchItemsAsync(string id, CancellationToken cancellationToken) {
            var searchUrl = $"{searchBaseUri}{Uri.EscapeDataString(id.Substring(kpPrefix.Length))}";
            var (searchStatus, searchHtml) = await CurlAsync(searchUrl, cancellationToken: cancellationToken);
            if (searchStatus != 200) {
                logger.LogWarning("Kinogo: search for {Id} answered {Status}", id, searchStatus);
                return null;
            }

            var filmMatch = Regex.Match(searchHtml, "href=\"(https://kinogo\\.luxury/\\d+-[^\"]+\\.html)\"");
            if (!filmMatch.Success) {
                logger.LogInformation("Kinogo: no film page for {Id}", id);
                return null;
            }

            var (filmStatus, filmHtml) = await CurlAsync(filmMatch.Groups[1].Value, cancellationToken: cancellationToken);
            if (filmStatus != 200) { return null; }

            var embedMatch = Regex.Match(filmHtml, "<iframe[^>]+src=\"(https://cinemar\\.cc/embed/[^\"]+)\"");
            if (!embedMatch.Success) {
                logger.LogInformation("Kinogo: no cinemar embed on {Url}", filmMatch.Groups[1].Value);
                return null;
            }
            var embedUrl = embedMatch.Groups[1].Value;

            var (embedStatus, embedHtml) = await CurlAsync(embedUrl, referer: filmMatch.Groups[1].Value, cancellationToken: cancellationToken);
            if (embedStatus != 200) { return null; }

            var configMatch = Regex.Match(embedHtml, "Cinemar\\((\\{.*?\\})\\)", RegexOptions.Singleline);
            if (!configMatch.Success) { return null; }

            string file;
            try {
                using var configDoc = JsonDocument.Parse(configMatch.Groups[1].Value.Replace("\\/", "/"));
                file = configDoc.RootElement.GetProperty("file").GetString() ?? "";
            } catch (JsonException) {
                return null; }

            try {
                return DecodeFile(file);
            } catch (Exception ex) {
                logger.LogWarning(ex, "Kinogo: failed to decode the #2 payload for {Id}", id);
                return null;
            }
        }

        // the #2 payload: strip the version prefix, dm = next 2 chars (a char code used as the
        // chunk separator), rotate each >32-char chunk by its last digit, rejoin, base64-decode
        internal static KinogoItem[] DecodeFile(string file) {
            if (file.StartsWith("#2", StringComparison.Ordinal)) { file = file.Substring(2); }
            var dm = int.Parse(file.Substring(0, 2));
            var separator = ((char)dm).ToString();

            var builder = new StringBuilder();
            foreach (var chunk in file.Substring(2).Split(separator)) {
                var e = int.Parse(chunk.Substring(chunk.Length - 1));
                if (chunk.Length > 32) {
                    builder.Append(chunk.Substring(2 * e, chunk.Length - 3 * e - 1));
                    builder.Append(chunk.Substring(0, e));
                } else {
                    builder.Append(chunk);
                }
            }

            var base64 = builder.ToString();
            var padding = base64.Length % 4;
            if (padding != 0) { base64 += new string('=', 4 - padding); }

            var json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
            return JsonSerializer.Deserialize<KinogoItem[]>(json, JsonSerializerOptions.Web) ?? [];
        }

        async Task<KinogoPlaylist?> LoadPlaylistAsync(KinogoItem item, CancellationToken cancellationToken) {
            try {
                var (status, body) = await CurlAsync(embedApiUri, referer: embedOrigin + "/", jsonBody: JsonSerializer.Serialize(item.Data), cancellationToken: cancellationToken);
                if (status != 200) { return null; }

                return JsonSerializer.Deserialize<KinogoPlaylist>(body, JsonSerializerOptions.Web);
            } catch (JsonException) {
                return null;
            }
        }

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

        // "[Русский]/static/subtitle/...rus.vtt,[English]/static/subtitle/...eng.vtt"
        Subtitles[]? BuildSubtitles(string? subtitle) {
            if (string.IsNullOrWhiteSpace(subtitle)) { return null; }

            var result = new List<Subtitles>();
            foreach (var pair in subtitle!.Split(',', StringSplitOptions.RemoveEmptyEntries)) {
                var match = Regex.Match(pair, "\\[(?<lang>[^\\]]+)\\](?<url>.+)");
                if (!match.Success) { continue; }

                var url = match.Groups["url"].Value;
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) {
                    url = embedOrigin + url;
                }
                result.Add(new Subtitles() {
                    Url = "/stream/proxy/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(url)),
                    Lang = ResolveSubtitleLang(match.Groups["lang"].Value, url)
                });
            }

            return result.Count > 0 ? result.ToArray() : null;
        }

        // the bracket labels are free-form; the vtt file names (rus/ukr/eng) are the reliable
        // fallback when the label does not map
        static string? ResolveSubtitleLang(string name, string url) {
            if (name.Contains("рус", StringComparison.OrdinalIgnoreCase)) { return "ru"; }
            if (name.Contains("укр", StringComparison.OrdinalIgnoreCase) || name.Contains("ukr", StringComparison.OrdinalIgnoreCase)) { return "uk"; }
            if (name.Contains("english", StringComparison.OrdinalIgnoreCase) || name.Contains("eng", StringComparison.OrdinalIgnoreCase)) { return "en"; }
            if (url.Contains("ukr", StringComparison.OrdinalIgnoreCase)) { return "uk"; }
            if (url.Contains("rus", StringComparison.OrdinalIgnoreCase)) { return "ru"; }
            if (url.Contains("eng", StringComparison.OrdinalIgnoreCase)) { return "en"; }
            return null;
        }

        public Task<IMediaSource> GetMedia(MediaLink link, RangeHeaderValue? range = null, CancellationToken cancellationToken = default) {
            // unreachable - CanGetMedia is false: kinogo streams go through /stream/proxy
            throw new NotSupportedException("KinogoCdnProvider does not serve play links; its streams go through /stream/proxy.");
        }

        #region IProxifiedMediaProvider
        public bool CanHandleUri(string uri) {
            return Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
                && parsed.Host.EndsWith("cinemap.cc", StringComparison.OrdinalIgnoreCase);
        }

        public string ToAbsoluteUri(string baseUri, string relativeUri) {
            return new Uri(new Uri(baseUri), relativeUri).ToString();
        }
        #endregion
    }
}