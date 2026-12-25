using Microsoft.Extensions.Configuration;

namespace Void.EXStremio.Web.Tests.Unit {
    public class WebServerPortTests {
        [Fact]
        public void ResolvePort_NoConfiguration_DefaultsTo5000() {
            Assert.Equal(5000, WebServer.ResolvePort(new ConfigurationBuilder().Build()));
        }

        [Fact]
        public void ResolvePort_Configured_ReturnsConfiguredPort() {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ServerPort"] = "5001" })
                .Build();

            Assert.Equal(5001, WebServer.ResolvePort(configuration));
        }

        [Fact]
        public void ResolvePort_EmptyValue_FallsBackToDefault() {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ServerPort"] = "" })
                .Build();

            Assert.Equal(5000, WebServer.ResolvePort(configuration));
        }
    }
}