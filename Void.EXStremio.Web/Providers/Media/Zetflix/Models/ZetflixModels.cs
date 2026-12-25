namespace Void.EXStremio.Web.Providers.Media.Zetflix.Models {
    // the videodb.php playerjs config (file:[...] literal with unquoted keys - normalized to
    // json before deserialization): movies are [{title:<voice>, file:<quality list>}],
    // serials are [{title:<voice>, folder:[{comment:"N серия", file:<quality list>}]}]
    class ZetflixPlayerjsEmbed {
        public ZetflixPlayerjsVoice[]? Pl { get; set; }

        // true when no entry carries a folder (movies carry the file directly)
        public bool Movie { get; set; }
    }

    class ZetflixPlayerjsVoice {
        public string? Title { get; set; }

        // movies: the quality-tagged file list
        public string? File { get; set; }

        // serials: the episode list of this voice
        public ZetflixPlayerjsEpisode[]? Folder { get; set; }
    }

    class ZetflixPlayerjsEpisode {
        // "N серия" - the episode number is read from here
        public string? Comment { get; set; }

        public string? File { get; set; }
    }
}