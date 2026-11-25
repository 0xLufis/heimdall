namespace Heimdall.Backend.Api.Security;

using Microsoft.Extensions.Hosting;

/// <summary>Environment checks for fail-closed security defaults.</summary>
public static class HostEnvironmentSecurityExtensions
{
    /// <summary>Name of the environment the test suite runs in.</summary>
    public const string TestEnvironmentName = "Test";

    /// <summary>
    /// True in Development and Test: the only environments in which missing secrets (agent key, webhook
    /// secret, signing key) may fall back to permissive development behaviour.
    /// </summary>
    public static bool IsDevelopmentOrTest(this IHostEnvironment environment)
        => environment.IsDevelopment() || environment.IsEnvironment(TestEnvironmentName);
}
