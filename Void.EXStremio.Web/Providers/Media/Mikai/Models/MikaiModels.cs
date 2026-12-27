using System.Text.Json;
using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Providers.Media.Mikai.Models {
    // GET /public/v1/anime?search={imdb} - the search indexes imdb ids exactly
    class MikaiSearch {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("total")] public int Total { get; set; }
        [JsonPropertyName("result")] public MikaiAnime[]? Result { get; set; }
    }

    class MikaiAnime {
        [JsonPropertyName("ids")] public MikaiIds? Ids { get; set; }
        [JsonPropertyName("titles")] public MikaiTitles? Titles { get; set; }
        [JsonPropertyName("episodes")] public int Episodes { get; set; }
    }

    class MikaiIds {
        [JsonPropertyName("mikai")] public int Mikai { get; set; }
        [JsonPropertyName("slug")] public string? Slug { get; set; }
        [JsonPropertyName("imdb")] public string? Imdb { get; set; }
    }

    class MikaiTitles {
        [JsonPropertyName("original")] public string? Original { get; set; }
        [JsonPropertyName("english")] public string? English { get; set; }
    }

    // GET /public/v1/anime/{mikai}/player - releases are voice-over tracks, each with
    // per-episode embed sources (ashdi/fenix/moon/tortuga)
    class MikaiPlayer {
        [JsonPropertyName("ok")] public bool Ok { get; set; }
        [JsonPropertyName("result")] public MikaiPlayerResult? Result { get; set; }
    }

    class MikaiPlayerResult {
        [JsonPropertyName("releases")] public MikaiRelease[]? Releases { get; set; }
    }

    class MikaiRelease {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("teams")] public MikaiTeam[]? Teams { get; set; }
        [JsonPropertyName("episodesCount")] public int EpisodesCount { get; set; }
        [JsonPropertyName("episodes")] public MikaiEpisode[]? Episodes { get; set; }
    }

    class MikaiTeam {
        [JsonPropertyName("name")] public string? Name { get; set; }
    }

    class MikaiEpisode {
        [JsonPropertyName("number")] public int Number { get; set; }
        [JsonPropertyName("label")] public string? Label { get; set; }
        [JsonPropertyName("sources")] public MikaiSource[]? Sources { get; set; }
    }

    class MikaiSource {
        [JsonPropertyName("provider")] public string? Provider { get; set; }
        [JsonPropertyName("embedUrl")] public string? EmbedUrl { get; set; }
    }
}