using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.Kodik.Models {
    // Kodik api (kodik-api.com) response shapes. The api uses snake_case keys,
    // which the camel-case naming policy of JsonSerializerExt does not cover - every
    // property carries an explicit JsonPropertyName.
    class KodikSearchResponse {
        [JsonPropertyName("total")]
        public int Total { get; set; }

        [JsonPropertyName("results")]
        public KodikMaterial[]? Results { get; set; }
    }

    // one search entry is one dub (translation) of a title; the link points at the
    // player embed page (//kodikplayer.com/serial|video/{media id}/{media hash}/720p)
    class KodikMaterial {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        // "anime-serial", "anime", "serial", "movie"... - the embed page's vInfo.type
        // is what /ftor actually wants, so this is only informational
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("link")]
        public string? Link { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("title_orig")]
        public string? TitleOrig { get; set; }

        [JsonPropertyName("translation")]
        public KodikTranslation? Translation { get; set; }

        [JsonPropertyName("year")]
        public int? Year { get; set; }

        [JsonPropertyName("episodes_count")]
        public int? EpisodesCount { get; set; }

        [JsonPropertyName("last_season")]
        public int? LastSeason { get; set; }

        [JsonPropertyName("last_episode")]
        public int? LastEpisode { get; set; }

        [JsonPropertyName("kinopoisk_id")]
        public string? KinopoiskId { get; set; }

        [JsonPropertyName("imdb_id")]
        public string? ImdbId { get; set; }

        // present when searching with with_episodes=true; keyed by season number.
        // kodik serves serials as separate per-season materials (one dub per season),
        // so this is what tells the seasons of one title apart
        [JsonPropertyName("seasons")]
        public Dictionary<string, KodikSeason>? Seasons { get; set; }
    }

    // one season of a serial material: its season embed link and, when the search
    // asked for episodes, the per-episode embed links keyed by episode number
    class KodikSeason {
        [JsonPropertyName("link")]
        public string? Link { get; set; }

        [JsonPropertyName("episodes")]
        public Dictionary<string, string>? Episodes { get; set; }
    }

    class KodikTranslation {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        // dub name ("2x2", "AniDUB", "AniRise", "OPRUS"...)
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        // "voice", "subtitle", "x2"...
        [JsonPropertyName("type")]
        public string? Type { get; set; }
    }

    // the urlParams json embedded in the player page - its signing fields are echoed
    // back to /ftor (ref arrives url-encoded and must be decoded before posting)
    class KodikUrlParams {
        [JsonPropertyName("d")]
        public string? D { get; set; }

        [JsonPropertyName("d_sign")]
        public string? DSign { get; set; }

        [JsonPropertyName("pd")]
        public string? Pd { get; set; }

        [JsonPropertyName("pd_sign")]
        public string? PDSign { get; set; }

        [JsonPropertyName("ref")]
        public string? Ref { get; set; }

        [JsonPropertyName("ref_sign")]
        public string? RefSign { get; set; }
    }

    // /ftor answer: {"links": {"360": [{"src": "...", "type": "..."}], "480": [...], ...}}
    // the src is caesar-shifted + base64-encoded; the quality key is a hint only - the
    // file behind it can be of another quality
    class KodikFtorResponse {
        [JsonPropertyName("links")]
        public Dictionary<string, KodikFtorLink[]>? Links { get; set; }
    }

    class KodikFtorLink {
        [JsonPropertyName("src")]
        public string? Src { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }
    }
}