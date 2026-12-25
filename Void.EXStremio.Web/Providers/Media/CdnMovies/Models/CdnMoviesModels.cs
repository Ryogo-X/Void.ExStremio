using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.CdnMovies.Models {
    // cdnmovies api (api.cdnmovies.net/v1) response shapes. The api uses snake_case keys,
    // which the camel-case naming policy of JsonSerializerExt does not cover - every
    // property carries an explicit JsonPropertyName.
    class CdnMoviesSearchResponse {
        [JsonPropertyName("data")]
        public CdnMoviesContent[]? Data { get; set; }
    }

    class CdnMoviesContent {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        // player embed url on the {tenant}.cdnmovies-stream.online host; the route only
        // answers with the api token appended (?token=...)
        [JsonPropertyName("iframe_src")]
        public string? IframeSrc { get; set; }

        // "фильм" | "сериал"
        [JsonPropertyName("content_type")]
        public string? ContentType { get; set; }

        [JsonPropertyName("ru_title")]
        public string? RuTitle { get; set; }

        [JsonPropertyName("orig_title")]
        public string? OrigTitle { get; set; }

        [JsonPropertyName("imdb_id")]
        public string? ImdbId { get; set; }

        [JsonPropertyName("kinopoisk_id")]
        public long? KinopoiskId { get; set; }

        [JsonPropertyName("translations")]
        public CdnMoviesTranslation[]? Translations { get; set; }

        [JsonPropertyName("last_season")]
        public int? LastSeason { get; set; }

        [JsonPropertyName("last_episode")]
        public int? LastEpisode { get; set; }
    }

    class CdnMoviesTranslation {
        [JsonPropertyName("id")]
        public int Id { get; set; }

        // dub name ("Полное дублирование (Мосфильм)", "[EN] Original (English)"...)
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("format_name")]
        public string? FormatName { get; set; }

        // rip source ("BD Rip"...), not pixels
        [JsonPropertyName("quality")]
        public string? Quality { get; set; }

        [JsonPropertyName("max_quality")]
        public int? MaxQuality { get; set; }
    }

    // decoded player payload (the Playerjs file:'...' json, base64 + decoy markers stripped).
    // serial: seasons -> episodes -> dubs; movie: dubs directly.
    class CdnMoviesPlayerSeason {
        // "1 сезон"
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("folder")]
        public CdnMoviesPlayerEpisode[]? Folder { get; set; }
    }

    class CdnMoviesPlayerEpisode {
        // "Серия 5"
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("folder")]
        public CdnMoviesPlayerFile[]? Folder { get; set; }
    }

    class CdnMoviesPlayerFile {
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        // quality playlist "[240p]<url>.mp4:hls:manifest[-v1-a2].m3u8,[360p]..." (the encoded
        // blob is decoded by CdnMoviesCdnProvider.DecodeFileValue before this point)
        [JsonPropertyName("file")]
        public string? File { get; set; }

        // "[RU]url,[EN]url"
        [JsonPropertyName("subtitle")]
        public string? Subtitle { get; set; }
    }
}