using System.Text.Json;
using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.Alloha.Models {
    // api.alloha.tv catalog response (?token={catalog}&kp={id} or &imdb={id})
    class AllohaApi {
        [JsonPropertyName("status")] public string? Status { get; set; }
        [JsonPropertyName("data")] public AllohaApiData? Data { get; set; }
    }

    class AllohaApiData {
        [JsonPropertyName("token_movie")] public string? TokenMovie { get; set; }
        [JsonPropertyName("iframe")] public string? Iframe { get; set; }
        [JsonPropertyName("translation")] public object? Translation { get; set; }
        [JsonPropertyName("translation_iframe")] public Dictionary<string, AllohaTranslationIframe>? TranslationIframe { get; set; }
        [JsonPropertyName("quality")] public string? Quality { get; set; }
        [JsonPropertyName("uhd")] public bool Uhd { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("seasons")] public JsonElement? Seasons { get; set; }
        [JsonPropertyName("seasons_count")] public int SeasonsCount { get; set; }
        [JsonPropertyName("last_episode")] public string? LastEpisode { get; set; }
    }

    class AllohaTranslationIframe {
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("iframe")] public string? Iframe { get; set; }
    }

    // POST /bnsi/movies/{actId} response - the stream ladder
    class AllohaBnsi {
        [JsonPropertyName("hlsSource")] public AllohaHlsSource[]? HlsSource { get; set; }
        [JsonPropertyName("pnk")] public string? Pnk { get; set; }
        [JsonPropertyName("pnr")] public string? Pnr { get; set; }
        [JsonPropertyName("pnc")] public string[]? Pnc { get; set; }
        [JsonPropertyName("pnw")] public int Pnw { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
    }

    class AllohaHlsSource {
        [JsonPropertyName("audioId")] public int AudioId { get; set; }
        [JsonPropertyName("label")] public string? Label { get; set; }
        // quality height ("2160") -> "https://…userplay.live/…/master.m3u8 or https://…play-revers.live/…/master.m3u8"
        [JsonPropertyName("quality")] public Dictionary<string, string>? Quality { get; set; }
    }
}
