namespace Void.EXStremio.Web.Providers.Media.LordFilm.Models {
    // the datavex/nextembed player answers with a js object literal, not json - the seasons
    // array and the audio/cc sub-objects are valid json and are deserialized directly, the
    // movie source block is parsed with regexes (see LordFilmCdnProvider.ParseEmbed)
    class NeSeason {
        public int Season { get; set; }
        public bool Blocked { get; set; }
        public NeEpisode[]? Episodes { get; set; }
    }

    class NeEpisode {
        public string? Episode { get; set; }
        public string? Hls { get; set; }
        // dasha takes precedence over dash (same as the lampac module)
        public string? Dasha { get; set; }
        public string? Dash { get; set; }
        public NeAudio? Audio { get; set; }
        public NeCc[]? Cc { get; set; }
        public string? Title { get; set; }
        public int Duration { get; set; }
    }

    class NeAudio {
        public string[]? Names { get; set; }
    }

    class NeCc {
        public string? Url { get; set; }
        public string? Name { get; set; }
    }

    // parsed embed: a movie carries a single source, a serial carries seasons with episodes
    class LordFilmEmbed {
        public LordFilmMovie? Movie { get; set; }
        public LordFilmSeason[]? Seasons { get; set; }
    }

    class LordFilmMovie {
        public string? Hls { get; set; }
        public string? Dash { get; set; }
        public string[]? AudioNames { get; set; }
        public LordFilmCc[]? Cc { get; set; }
    }

    class LordFilmSeason {
        public int Season { get; set; }
        public LordFilmEpisode[] Episodes { get; set; } = [];
    }

    class LordFilmEpisode {
        public string Episode { get; set; } = string.Empty;
        public string? Hls { get; set; }
        public string? Dash { get; set; }
        public string[]? AudioNames { get; set; }
        public LordFilmCc[]? Cc { get; set; }
        public string? Title { get; set; }
    }

    class LordFilmCc {
        public string Url { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
    }

    // one /search-result/ hit
    class LordFilmSearchItem {
        public string Uri { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Year { get; set; } = string.Empty;
    }
}