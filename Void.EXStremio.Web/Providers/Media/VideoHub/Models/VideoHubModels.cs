namespace Void.EXStremio.Web.Providers.Media.VideoHub.Models {
    // plapi.cdnvideohub.com player api shapes. The api uses camelCase keys, which the
    // naming policy of JsonSerializerExt covers - no explicit JsonPropertyName needed.
    class VideoHubPlaylist {
        public string? TitleName { get; set; }

        public bool IsSerial { get; set; }

        // short-lived playback token for the video endpoint
        public string? Vt { get; set; }

        public VideoHubItem[]? Items { get; set; }
    }

    class VideoHubItem {
        public string? VkId { get; set; }

        // voice-over kind ("Дублированная", "Озвучка LostFilm"...) - movies carry this
        public string? VoiceType { get; set; }

        // dub studio ("LostFilm", "HDrezka Studio"...) - serials carry this
        public string? VoiceStudio { get; set; }

        public int Season { get; set; }

        public int Episode { get; set; }
    }

    class VideoHubVideo {
        // "STATUS_OK" on success
        public string? Status { get; set; }

        public VideoHubSources? Sources { get; set; }

        // top-level fallback the lampac module reads when sources is absent
        public string? HlsUrl { get; set; }
    }

    class VideoHubSources {
        // vk okcdn master playlist; its variant uris are extension-less root-relative
        // paths (/expires/.../video/) and the master binds segments to the fetching ip
        public string? HlsUrl { get; set; }
    }
}