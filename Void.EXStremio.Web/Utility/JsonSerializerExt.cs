using System.Text.Json;
using System.Text;

namespace Void.EXStremio.Web.Utility {
    public static class JsonSerializerExt {
        public static async ValueTask<T?> DeserializeAsync<T>(string json, JsonSerializerOptions? options = null, CancellationToken cancellationToken = default) {
            if (options == null) {
                options = new JsonSerializerOptions() {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                };
            }

            // async so the stream lives until the deserialization actually completes
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return await JsonSerializer.DeserializeAsync<T>(ms, options, cancellationToken);
        }

        public static async Task<string> SerializeAsync<T>(T value, JsonSerializerOptions? options = null, CancellationToken cancellationToken = default) {
            if (options == null) {
                options = new JsonSerializerOptions() {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                };
            }

            using (var ms = new MemoryStream()) {
                await JsonSerializer.SerializeAsync(ms, value, options, cancellationToken);

                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }
    }
}
