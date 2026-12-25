using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.AllohaTv.Models {
    class AllohaTvSearchV2Response {
        public AllohaTvSearchV2Data? Data { get; set; }
    }

    class AllohaTvSearchV2Data {
        [JsonPropertyName("name")]
        public string? Title { get; set; }
        [JsonPropertyName("original_name")]
        public string? TitleOriginal { get; set; }
        [JsonPropertyName("year")]
        public int Year { get; set; }
        // token_movie - used to build the player url
        [JsonPropertyName("token")]
        public string? Token { get; set; }
        [JsonPropertyName("translations")]
        public AllohaTvTranslationResponse[]? Translations { get; set; }
        // serial-only
        [JsonPropertyName("seasons")]
        public AllohaTvSeason[]? Seasons { get; set; }
        [JsonPropertyName("seasons_count")]
        public int SeasonsCount { get; set; }
        [JsonPropertyName("last_episode")]
        public int LastEpisode { get; set; }
        [JsonPropertyName("iframe")]
        public string? Iframe { get; set; }
        [JsonPropertyName("category")]
        public AllohaTvCategory? Category { get; set; }
    }

    class AllohaTvCategory {
        [JsonPropertyName("slug")]
        public string? Slug { get; set; }
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    class AllohaTvSeason {
        [JsonPropertyName("season")]
        public int Season { get; set; }
        [JsonPropertyName("episodes_count")]
        public int EpisodesCount { get; set; }
        [JsonPropertyName("iframe")]
        public string? Iframe { get; set; }
        [JsonPropertyName("episodes")]
        public AllohaTvEpisode[]? Episodes { get; set; }
    }

    class AllohaTvEpisode {
        [JsonPropertyName("episode")]
        public int Episode { get; set; }
        [JsonPropertyName("iframe")]
        public string? Iframe { get; set; }
        [JsonPropertyName("translations")]
        public AllohaTvTranslationResponse[]? Translations { get; set; }
    }

    class AllohaTvTranslationResponse {
        [JsonPropertyName("id")]
        public long Id { get; set; }
        [JsonPropertyName("name")]
        public string? Name { get; set; }
        [JsonPropertyName("quality")]
        public string? Quality { get; set; }
        [JsonPropertyName("iframe")]
        public string? Iframe { get; set; }
        [JsonPropertyName("uhd")]
        public bool Uhd { get; set; }
        [JsonPropertyName("resolutions")]
        public int[]? Resolutions { get; set; }
    }

    // response of POST /bnsi/movies/{id_file}
    class AllohaTvBnsiResponse {
        [JsonPropertyName("status")]
        public string? Status { get; set; }
        [JsonPropertyName("hlsSource")]
        public AllohaTvHlsSourceResponse[]? HlsSource { get; set; }
    }

    class AllohaTvHlsSourceResponse {
        [JsonPropertyName("label")]
        public string? Label { get; set; }
        // quality height ("360", "720", ...) -> blob master.m3u8 url
        [JsonPropertyName("quality")]
        public Dictionary<string, string>? Quality { get; set; }
    }
}