using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Void.EXStremio.Web.Providers.Media.Kodik;

namespace Void.EXStremio.Web.Tests.Unit {
    // Unit tests: the caesar+base64 link decryption and the ftor endpoint extraction,
    // pinned against shapes captured from the live kodik player.
    public class KodikDecryptTests {
        static KodikCdnProvider CreateProvider() {
            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
            services.AddHttpClient();
            var factory = services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>();
            return new KodikCdnProvider(factory, new MemoryCache(new MemoryCacheOptions()), NullLogger<KodikCdnProvider>.Instance);
        }

        // mirrors the cdn's encoding: base64 first, then the base64 string's letters
        // are caesar-shifted by n (TryDecodeSrc reverses the shift, not the order)
        static string EncodeSrc(string url, int shift) {
            var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(url));
            var sb = new StringBuilder(b64.Length);
            foreach (var c in b64) {
                if (c >= 'A' && c <= 'Z') { sb.Append((char)((c - 'A' + shift) % 26 + 'A')); }
                else if (c >= 'a' && c <= 'z') { sb.Append((char)((c - 'a' + shift) % 26 + 'a')); }
                else { sb.Append(c); }
            }

            return sb.ToString();
        }

        [Fact]
        public void TryDecodeSrc_KnownUrl_RoundTrips() {
            var url = "https://p14.solodcdn.com/s/m/aHR0cHM6/abc123:2026122507/480.mp4:hls:manifest.m3u8";
            var encoded = EncodeSrc(url, 7);

            // decoding shifts by +19 to undo the +7 encoding
            Assert.Equal(url, KodikCdnProvider.TryDecodeSrc(encoded, (26 - 7) % 26));
        }

        [Fact]
        public void TryDecodeSrc_LiveCapture_DecodesToSolodcdnManifest() {
            // captured from a live /ftor answer (shift 18); the decoded blob runs past
            // the url into junk, which must be trimmed at the .m3u8 extension
            var encoded = "iPZ0kPU6Tg9eUBYck29aj2ZrHO4cG29bT3UdjA9pANQeG0pVVsf5WExqZhsfEsZRlEUgWFVqUtRyEsk0lDsgWFVUU1H6EtpSUEVPmPHHD1R6BPxHU1tyEufWDNMgBNlDUC1FCFZWZM5zBEsfiDtyZFpUDNRzB0lSjDtbDubHmsxzBvkdUuNqHEG1GEC3V2GeHEG1UhDtGhtpHLtpVLDrVBUgHuDuVhM0WLIgVhZsGrshVuRpV2QfV2NqUOC4HBluVOQ4HrwgULQ2UBQgVBI3ThU2UK5bkLY6iOfhWu1pjutuHFV0Tu0hlBo";

            var url = KodikCdnProvider.TryDecodeSrc(encoded, 18);

            Assert.NotNull(url);
            Assert.StartsWith("https://p14.solodcdn.com/", url);
            Assert.EndsWith(".m3u8", url);
            Assert.Contains(".mp4:hls:manifest.m3u8", url);
        }

        [Fact]
        public void TryDecodeSrc_WrongShift_ReturnsNull() {
            var url = "https://p14.solodcdn.com/x/720.mp4:hls:manifest.m3u8";
            var encoded = EncodeSrc(url, 5);

            Assert.Null(KodikCdnProvider.TryDecodeSrc(encoded, 6));
        }

        [Fact]
        public void DecryptSrc_FindsShiftWithoutCache() {
            var provider = CreateProvider();
            var url = "https://cloud2.solodcdn.com/useruploads/abc/360.mp4:hls:manifest.m3u8";

            Assert.Equal(url, provider.DecryptSrc(EncodeSrc(url, 11)));
        }

        [Fact]
        public void FindFtorEndpoint_AtobCall_ReturnsEndpoint() {
            var js = "var url=atob(\"L2Z0b3I=\");$.ajax({";

            Assert.Equal("/ftor", KodikCdnProvider.FindFtorEndpoint(js));
        }

        [Fact]
        public void FindFtorEndpoint_AjaxSliceFallback_ReturnsEndpoint() {
            // the python-parser fallback: the base64 sits 30 chars after "$.ajax" and
            // stops 3 chars before "cache:!1"
            var js = "$.ajax" + new string('x', 24) + "L2Z0b3I=" + "xyz" + "cache:!1";

            Assert.Equal("/ftor", KodikCdnProvider.FindFtorEndpoint(js));
        }
    }
}