using Microsoft.Extensions.DependencyInjection;
using Void.EXStremio.Web.Models;
using Void.EXStremio.Web.Providers;

namespace Void.EXStremio.Web.Tests.Unit {
    // ProviderRegistrar discovers providers by scanning an assembly, registers each provider
    // interface it implements, and gates providers on a "*Config" dependency whose CONFIG_API_KEY
    // env var is present. Driven against the test assembly with purpose-built provider types.
    public class ProviderRegistrarTests {
        const string ConfigKeyEnv = "TEST_REGISTRAR_CONFIG_KEY";

        class TestRegistrarConfig {
            public const string CONFIG_API_KEY = ConfigKeyEnv;
            public TestRegistrarConfig(string apiKey) { }
        }

        class TestNoConfigMetaProvider : IMetadataProvider {
            public Task<ExtendedMeta?> GetMetadataAsync(string type, string id, CancellationToken cancellationToken = default)
                => Task.FromResult<ExtendedMeta?>(null);
        }

        class TestConfigMetaProvider : IMetadataProvider {
            readonly TestRegistrarConfig config;
            public TestConfigMetaProvider(TestRegistrarConfig config) { this.config = config; }
            public Task<ExtendedMeta?> GetMetadataAsync(string type, string id, CancellationToken cancellationToken = default)
                => Task.FromResult<ExtendedMeta?>(null);
        }

        class TestMultiProvider : IMetadataProvider, IKinopoiskIdProvider {
            public Task<ExtendedMeta?> GetMetadataAsync(string type, string id, CancellationToken cancellationToken = default)
                => Task.FromResult<ExtendedMeta?>(null);
            public Task<string?> GetKinopoiskIdAsync(string imdbId, CancellationToken cancellationToken = default)
                => Task.FromResult<string?>(null);
        }

        static bool RegisteredAs(IServiceCollection services, Type service, Type implementation) =>
            services.Any(d => d.ServiceType == service && d.ImplementationType == implementation);

        static bool Registered(IServiceCollection services, Type implementation) =>
            services.Any(d => d.ImplementationType == implementation);

        [Fact]
        public void Register_ConfigEnvMissing_SkipsProviderAndWarns() {
            Environment.SetEnvironmentVariable(ConfigKeyEnv, null);
            var services = new ServiceCollection();

            var warnings = ProviderRegistrar.Register(services, typeof(ProviderRegistrarTests).Assembly);

            // the config-less provider is registered regardless
            Assert.True(RegisteredAs(services, typeof(IMetadataProvider), typeof(TestNoConfigMetaProvider)));
            // the config-gated provider is skipped because its env var is absent
            Assert.False(Registered(services, typeof(TestConfigMetaProvider)));
            Assert.Contains(warnings, w => w.Contains(nameof(TestConfigMetaProvider)) && w.Contains(ConfigKeyEnv));
        }

        [Fact]
        public void Register_ConfigEnvPresent_RegistersProviderAndConfigSingleton() {
            Environment.SetEnvironmentVariable(ConfigKeyEnv, "test-key");
            try {
                var services = new ServiceCollection();

                ProviderRegistrar.Register(services, typeof(ProviderRegistrarTests).Assembly);

                Assert.True(RegisteredAs(services, typeof(IMetadataProvider), typeof(TestConfigMetaProvider)));
                // the config singleton is registered so the provider can be constructed
                Assert.Contains(services, d => d.ServiceType == typeof(TestRegistrarConfig));
            } finally {
                Environment.SetEnvironmentVariable(ConfigKeyEnv, null);
            }
        }

        [Fact]
        public void Register_MultiInterfaceProvider_RegisteredForEachInterface() {
            Environment.SetEnvironmentVariable(ConfigKeyEnv, null);
            var services = new ServiceCollection();

            ProviderRegistrar.Register(services, typeof(ProviderRegistrarTests).Assembly);

            Assert.True(RegisteredAs(services, typeof(IMetadataProvider), typeof(TestMultiProvider)));
            Assert.True(RegisteredAs(services, typeof(IKinopoiskIdProvider), typeof(TestMultiProvider)));
        }
    }
}