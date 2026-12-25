using System.Text.Json;
using System.Text.Json.Serialization;

namespace Void.EXStremio.Web.Models.TMDB {
    // tmdb sends "" (not null) for unknown dates - map those to null instead of throwing
    public class EmptyToNullDateTimeConverter : JsonConverter<DateTime?> {
        public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            if (reader.TokenType != JsonTokenType.String) { return null; }
            return reader.TryGetDateTime(out var date) ? date : null;
        }

        public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options) {
            if (value.HasValue) { writer.WriteStringValue(value.Value); }
            else { writer.WriteNullValue(); }
        }
    }
}