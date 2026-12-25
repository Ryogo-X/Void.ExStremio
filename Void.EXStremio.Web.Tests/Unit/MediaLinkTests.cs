using System.Text;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    // MediaLink encodes a source uri into a /stream/play link; the controller decodes it back.
    // These cover the encode/decode round-trip and the playlist classification.
    public class MediaLinkTests {
        [Fact]
        public void GetUri_Direct_ReturnsSourceUriUnchanged() {
            var source = new Uri("https://cdn.example.com/movie.mp4");
            var link = new MediaLink(source, "stub", MediaFormatType.MP4, "1080", MediaProxyType.Direct);

            Assert.Same(source, link.GetUri());
        }

        [Fact]
        public void GetUri_Proxy_RoundTripsSourceUriAndQueryParams() {
            var source = new Uri("https://cdn.example.com/a/b movie.mp4?x=1");
            var link = new MediaLink(source, "STUB", MediaFormatType.HLS, "720", MediaProxyType.Proxy);

            var uri = link.GetUri();

            // relative play link carrying the encoded source + the link params
            Assert.False(uri.IsAbsoluteUri);
            var parts = uri.ToString().Split('?', 2);
            var path = parts[0];
            var query = parts.Length > 1 ? parts[1] : "";
            Assert.StartsWith("/stream/play/", path);
            Assert.Contains("source=stub", query); // sourceType lowercased
            Assert.Contains("format=HLS", query);
            Assert.Contains("quality=720", query);

            // decode the base64 segment back to the original uri (mirrors StreamController.TryDecodeUrl)
            var segment = path.Substring("/stream/play/".Length);
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(Uri.UnescapeDataString(segment)));
            Assert.Equal(source.ToString(), decoded);
        }

        [Fact]
        public void IsPlaylist_DashAndHls_True_OtherwiseFalse() {
            Assert.True(new MediaLink(new Uri("https://x/a.m3u8"), "s", MediaFormatType.HLS, "0").IsPlaylist());
            Assert.True(new MediaLink(new Uri("https://x/a.mpd"), "s", MediaFormatType.DASH, "0").IsPlaylist());
            Assert.False(new MediaLink(new Uri("https://x/a.mp4"), "s", MediaFormatType.MP4, "0").IsPlaylist());
            Assert.False(new MediaLink(new Uri("https://x/a"), "s", MediaFormatType.Undefined, "0").IsPlaylist());
        }

        [Fact]
        public void ToString_ReturnsGetUriString() {
            var link = new MediaLink(new Uri("https://cdn.example.com/a.mp4"), "stub", MediaFormatType.MP4, "1080");
            Assert.Equal(link.GetUri().ToString(), link.ToString());
        }
    }
}