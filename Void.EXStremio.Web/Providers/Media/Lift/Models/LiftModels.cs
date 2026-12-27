namespace Void.EXStremio.Web.Providers.Media.Lift.Models {
    // zenithjs embed answers: serials carry a quoted-key "seasons:" json array, movies an
    // unquoted-key "source: {...}" block inside makePlayer({...}). the camelcase naming
    // policy of JsonSerializerExt maps the lowercase live keys onto these pascal props.
    class LiftEmbed {
        public LiftSeason[]? Seasons { get; set; }
        public LiftMovie? Movie { get; set; }
    }

    class LiftSeason {
        public int Season { get; set; }
        public LiftEpisode[]? Episodes { get; set; }
    }

    class LiftEpisode {
        public string? Episode { get; set; }
        public string? Hls { get; set; }
        public string? Dash { get; set; }
        public LiftAudio? Audio { get; set; }
        public LiftCc[]? Cc { get; set; }

        public string[]? AudioNames => LiftAudioNames.Filter(Audio);
    }

    class LiftMovie {
        public string? Hls { get; set; }
        public string? Dash { get; set; }
        public string? Title { get; set; }
        public LiftAudio? Audio { get; set; }
        public LiftCc[]? Cc { get; set; }

        public string[]? AudioNames => LiftAudioNames.Filter(Audio);
    }

    class LiftAudio {
        public string[]? Names { get; set; }
    }

    class LiftCc {
        public string? Url { get; set; }
        public string? Name { get; set; }
    }

    static class LiftAudioNames {
        // blank and "delete" entries are dropped (lampac ValidVoice semantics) - they are
        // placeholders for removed dubs, not names a player can show
        public static string[]? Filter(LiftAudio? audio) {
            if (audio?.Names == null) { return null; }

            var names = audio.Names
                .Where(x => !string.IsNullOrWhiteSpace(x) && !x.Trim().Equals("delete", StringComparison.OrdinalIgnoreCase))
                .Select(x => x.Trim())
                .ToArray();

            return names.Length > 0 ? names : null;
        }
    }
}
