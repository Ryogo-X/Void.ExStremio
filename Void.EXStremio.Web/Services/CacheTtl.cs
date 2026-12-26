namespace Void.EXStremio.Web.Services {
    // Central registry of cache TTLs and entry weights. Every cache.Set call site reads
    // from here so the lifetimes live in one place instead of being sprinkled across
    // services and providers.
    public static class CacheTtl {
        // negative entries (failed lookups): short, to avoid hammering providers
        public static readonly TimeSpan Negative = TimeSpan.FromMinutes(1);
        // resolved id mappings (imdb -> kp, veoveo content-id): stable for a day
        public static readonly TimeSpan Id = TimeSpan.FromHours(24);
        // enriched meta (cinemeta/tmdb/kinopoisk): changes rarely
        public static readonly TimeSpan Meta = TimeSpan.FromHours(12);
        // provider search responses
        public static readonly TimeSpan Search = TimeSpan.FromHours(4);
        // edge-derived streams/playlists: tokens expire fast
        public static readonly TimeSpan Edge = TimeSpan.FromMinutes(2);
        // provider stream urls whose cdn signatures expire within hours (kodik solodcdn)
        public static readonly TimeSpan Stream = TimeSpan.FromHours(1);
        // cdn host liveness verdicts (dns probes): hosts die on a scale of weeks
        public static readonly TimeSpan Host = TimeSpan.FromMinutes(30);

        // uniform entry weight; the cache's SizeLimit counts these
        public const long EntrySize = 1;
    }
}