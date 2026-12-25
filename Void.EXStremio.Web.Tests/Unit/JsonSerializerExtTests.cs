using System.Text.Json;
using Void.EXStremio.Web.Utility;

namespace Void.EXStremio.Web.Tests.Unit {
    public class JsonSerializerExtTests {
        class Payload {
            public string? PropertyName { get; set; }
            public int Count { get; set; }
        }

        [Fact]
        public async Task DeserializeAsync_UsesCamelCaseByDefault() {
            var payload = await JsonSerializerExt.DeserializeAsync<Payload>("""{"propertyName":"x","count":2}""");

            Assert.NotNull(payload);
            Assert.Equal("x", payload.PropertyName);
            Assert.Equal(2, payload.Count);
        }

        [Fact]
        public async Task DeserializeAsync_CustomOptions_Applied() {
            var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

            var payload = await JsonSerializerExt.DeserializeAsync<Payload>("""{"property_name":"y"}""", options);

            Assert.NotNull(payload);
            Assert.Equal("y", payload.PropertyName);
        }

        [Fact]
        public async Task SerializeDeserialize_RoundTrips() {
            var payload = new Payload { PropertyName = "x", Count = 2 };

            var json = await JsonSerializerExt.SerializeAsync(payload);
            var roundTripped = await JsonSerializerExt.DeserializeAsync<Payload>(json);

            Assert.NotNull(roundTripped);
            Assert.Equal(payload.PropertyName, roundTripped.PropertyName);
            Assert.Equal(payload.Count, roundTripped.Count);
        }
    }
}