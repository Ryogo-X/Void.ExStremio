namespace Void.EXStremio.Web.Models {
    class IMediaSource {
        public string ContentType { get; }

        public IMediaSource(string contentType) {
            ContentType = contentType;
        }
    }

    class StreamMediaSource : IMediaSource {
        public Stream Stream { get; }
        // null = upstream length unknown (chunked); the controller then omits Content-Length
        public long? ContentLength { get; }
        public string? AcceptRanges { get; set; }
        public string? ContentRange { get; set; }

        public StreamMediaSource(string contentType, Stream stream, long? contentLength) : base(contentType) {
            Stream = stream;
            ContentLength = contentLength;
        }
    }

    class PlaylistMediaSource : IMediaSource {
        public byte[] Content { get; }

        public PlaylistMediaSource(string contentType, byte[] content) : base(contentType) {
            Content = content;
        }
    }
}