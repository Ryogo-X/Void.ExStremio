using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Void.EXStremio.Web.Models;

namespace Void.EXStremio.Web.Providers {
    // Discovers provider implementations by scanning the assembly instead of listing them by hand.
    // A provider is registered for every provider interface it implements. Providers that depend on
    // a config object (a constructor parameter whose type name ends in "Config" and that exposes a
    // CONFIG_API_KEY constant) are skipped with a warning when that environment variable is missing,
    // so adding a new provider only requires dropping the class in - no Program.cs edit.
    static class ProviderRegistrar {
        static readonly Type[] ProviderInterfaces = {
            typeof(IMetadataProvider),
            typeof(IAdditionalMetadataProvider),
            typeof(ICatalogProvider),
            typeof(IKinopoiskIdProvider),
            typeof(IKinopoiskFallbackIdProvider),
            typeof(IMediaProvider),
        };

        public static List<string> Register(IServiceCollection services, Assembly assembly) {
            var warnings = new List<string>();
            var registeredConfigs = new HashSet<Type>();

            foreach (var type in assembly.GetTypes()) {
                if (type.IsAbstract || type.IsInterface) { continue; }

                var interfaces = ProviderInterfaces.Where(type.IsAssignableTo).ToArray();
                if (interfaces.Length == 0) { continue; }

                var ctor = type.GetConstructors()
                    .OrderByDescending(c => c.GetParameters().Length)
                    .FirstOrDefault();
                if (ctor == null) {
                    warnings.Add($"[INIT] {type.Name} has no public constructor - skipped.");
                    continue;
                }

                // config gating: register the config singleton, or skip the provider if its key is absent
                var missingConfig = false;
                foreach (var param in ctor.GetParameters()) {
                    var configType = param.ParameterType;
                    if (!configType.Name.EndsWith("Config") || !registeredConfigs.Add(configType)) { continue; }

                    var keyField = configType.GetField("CONFIG_API_KEY", BindingFlags.Public | BindingFlags.Static);
                    var envName = keyField?.GetRawConstantValue() as string ?? configType.Name;
                    var apiKey = Environment.GetEnvironmentVariable(envName);
                    if (string.IsNullOrEmpty(apiKey)) {
                        missingConfig = true;
                        warnings.Add($"[INIT] {type.Name} provider not initialized - environment variable {envName} is missing.");
                        break;
                    }

                    services.AddSingleton(configType, _ => Activator.CreateInstance(configType, apiKey)!);
                }
                if (missingConfig) { continue; }

                foreach (var iface in interfaces) {
                    services.AddSingleton(iface, type);
                }
            }

            return warnings;
        }
    }
}