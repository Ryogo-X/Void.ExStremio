using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.Kinogo.Models {
    // one entry of the decoded cinemar "#2" file payload - a voice-over (movie) or an
    // episode (serial); `data` is the encrypted blob POSTed to /api/playlist/load
    class KinogoItem {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("title")] public string? Title { get; set; }
        [JsonPropertyName("title2")] public string? Title2 { get; set; }
        [JsonPropertyName("data")] public string? Data { get; set; }
        [JsonPropertyName("file")] public string? File { get; set; }
    }

    // POST /api/playlist/load response - the playlist object itself (no success wrapper)
    class KinogoPlaylist {
        [JsonPropertyName("file")] public string? File { get; set; }
        [JsonPropertyName("duration")] public int Duration { get; set; }
        [JsonPropertyName("subtitle")] public string? Subtitle { get; set; }
    }
}