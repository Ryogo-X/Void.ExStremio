using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.Aniliberty.Models {
    // AniLiberty API v1 (aniliberty.top) response shapes. The api uses snake_case keys,
    // which the camel-case naming policy of JsonSerializerExt does not cover - every
    // property carries an explicit JsonPropertyName.
    class AnilibertyRelease {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        [JsonPropertyName("year")]
        public int Year { get; set; }

        [JsonPropertyName("alias")]
        public string? Alias { get; set; }

        [JsonPropertyName("name")]
        public AnilibertyReleaseName? Name { get; set; }

        [JsonPropertyName("episodes_total")]
        public int? EpisodesTotal { get; set; }
    }

    class AnilibertyReleaseName {
        // russian title
        [JsonPropertyName("main")]
        public string? Main { get; set; }

        // romaji title
        [JsonPropertyName("english")]
        public string? English { get; set; }

        [JsonPropertyName("alternative")]
        public string? Alternative { get; set; }
    }

    // /anime/releases/{alias}?include=episodes answers {"episodes": [...]} only - the
    // release fields are absent, so they are taken from the search result instead
    class AnilibertyEpisodesResponse {
        [JsonPropertyName("episodes")]
        public AnilibertyEpisode[]? Episodes { get; set; }
    }

    class AnilibertyEpisode {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("name_english")]
        public string? NameEnglish { get; set; }

        [JsonPropertyName("ordinal")]
        public int Ordinal { get; set; }

        // direct VOD hls playlists on cache.libria.fun - no referer/cookie needed
        [JsonPropertyName("hls_480")]
        public string? Hls480 { get; set; }

        [JsonPropertyName("hls_720")]
        public string? Hls720 { get; set; }

        [JsonPropertyName("hls_1080")]
        public string? Hls1080 { get; set; }
    }
}