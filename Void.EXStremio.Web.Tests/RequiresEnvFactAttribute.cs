using Xunit;

namespace Void.EXStremio.Web.Tests {
    // A Fact that is skipped when an environment variable is unset - the attribute is
    // constructed at test discovery, so the env check happens when `dotnet test` runs.
    // Makes live-API integration tests opt-in without turning a plain `dotnet test` red.
    [AttributeUsage(AttributeTargets.Method)]
    public class RequiresEnvFactAttribute : FactAttribute {
        public RequiresEnvFactAttribute(string envVar) {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(envVar))) {
                Skip = $"environment variable {envVar} is not set";
            }
        }
    }
}