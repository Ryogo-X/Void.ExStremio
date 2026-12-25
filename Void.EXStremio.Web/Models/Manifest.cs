namespace Void.EXStremio.Web.Models {
    public class Manifest {
        public required string Id { get; set; }
        public required string Version { get; set; }
        public required string Name { get; set; }
        public string? Description { get; set; }
        public required string[] Types { get; set; }
        public required Catalog[] Catalogs { get; set; }
        public required object[] Resources { get; set; }
        public required string[] IdPrefixes { get; set; }
    }

    public class Catalog {
        public string? Type { get; set; }
        public string? Id { get; set; }
        public string? Name { get; set; }
        public ExtraParam[]? Extra { get; set; }
    }

    public class ExtraParam {
        public string? Name { get; set; }
        public bool IsRequired { get; set; }
    }
}
