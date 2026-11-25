namespace Heimdall.Contracts.Configuration;

using System;

/// <summary>
/// Strongly-typed feature flags governing backend API behavior, development tools,
/// OpenAPI/Swagger documentation, permissive CORS policies, simulated Active Directory preview imports,
/// and verbose diagnostic telemetry dumps.
/// </summary>
public sealed class BackendFeatureFlags
{
    public const string EnableDevEnvVar = "HEIMDALL_ENABLE_DEV";
    public const string EnableDebugEnvVar = "HEIMDALL_ENABLE_DEBUG";
    public const string LegacyDebugEnvVar = "HEIMDALL_DEBUG";
    public const string AspNetCoreEnvVar = "ASPNETCORE_ENVIRONMENT";
    public const string DotNetEnvVar = "DOTNET_ENVIRONMENT";

    /// <summary>
    /// Governs development features, developer exception pages, Swagger/OpenAPI endpoints,
    /// permissive dev CORS, mock AD simulation endpoints, and dev overrides/seeding.
    /// Defaults to false in production deployments for strict security;
    /// enabled if HEIMDALL_ENABLE_DEV is truthy or environment is "Development".
    /// </summary>
    public bool EnableDevFeatures { get; set; }

    /// <summary>
    /// Governs verbose diagnostic dumps, raw telemetry debug exports, and internal state inspection.
    /// Debug features are compiled only into dev builds (<c>HEIMDALL_DEV</c>, like the dev features); inside such a
    /// build they are enabled if HEIMDALL_ENABLE_DEBUG or HEIMDALL_DEBUG is truthy (default off). A release build
    /// ignores the switch (<see cref="DebugFeaturesNotInBuild"/>).
    /// </summary>
    public bool EnableDebugFeatures { get; set; }

    /// <summary>
    /// True when dev features were requested (<c>HEIMDALL_ENABLE_DEV</c> or configuration) but refused because
    /// the environment is Production. Dev features need the Development environment, or an explicit flag in
    /// an environment other than Production (e.g. Staging).
    /// </summary>
    public bool DevFeaturesRefusedInProduction { get; private set; }

    /// <summary>
    /// True when dev features were requested but this build does not contain them (compiled without
    /// <c>HEIMDALL_DEV</c>, e.g. any <c>-c Release</c> build; see <see cref="HeimdallBuild"/>).
    /// </summary>
    public bool DevFeaturesNotInBuild { get; private set; }

    /// <summary>
    /// True when debug features were requested (<c>HEIMDALL_ENABLE_DEBUG</c> / <c>HEIMDALL_DEBUG</c> or configuration)
    /// but this build does not contain them: they share the dev features' build flag (<c>HEIMDALL_DEV</c>).
    /// </summary>
    public bool DebugFeaturesNotInBuild { get; private set; }

    /// <summary>
    /// Factory creating feature flags from environment variables.
    /// </summary>
    public static BackendFeatureFlags FromEnvironment(string? environmentName = null)
    {
        // 1. EnableDevFeatures
        bool devFeatures = false;
        var devEnv = Environment.GetEnvironmentVariable(EnableDevEnvVar);
        if (!string.IsNullOrWhiteSpace(devEnv))
        {
            devFeatures = IsTruthy(devEnv);
        }
        else
        {
            var env = environmentName
                      ?? Environment.GetEnvironmentVariable(AspNetCoreEnvVar)
                      ?? Environment.GetEnvironmentVariable(DotNetEnvVar);
            devFeatures = string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase);
        }

        // 2. EnableDebugFeatures
        bool debugFeatures = false;
        var debugEnv = Environment.GetEnvironmentVariable(EnableDebugEnvVar)
                       ?? Environment.GetEnvironmentVariable(LegacyDebugEnvVar);
        if (!string.IsNullOrWhiteSpace(debugEnv))
        {
            debugFeatures = IsTruthy(debugEnv);
        }

        return new BackendFeatureFlags
        {
            EnableDevFeatures = devFeatures,
            EnableDebugFeatures = debugFeatures
        }.EnforceProductionPolicy(environmentName);
    }

    /// <summary>
    /// Factory creating feature flags by evaluating custom value provider delegates (e.g., config[key]) and environment variables.
    /// </summary>
    public static BackendFeatureFlags FromProvider(Func<string, string?>? valueProvider, string? environmentName = null)
    {
        var flags = FromEnvironment(environmentName);

        if (valueProvider == null)
            return flags;

        var devVal = valueProvider("BackendFeatureFlags:EnableDevFeatures")
                     ?? valueProvider("EnableDevFeatures")
                     ?? valueProvider(EnableDevEnvVar);

        if (!string.IsNullOrWhiteSpace(devVal) && bool.TryParse(devVal, out var devParsed))
        {
            flags.EnableDevFeatures = devParsed;
        }

        var debugVal = valueProvider("BackendFeatureFlags:EnableDebugFeatures")
                       ?? valueProvider("EnableDebugFeatures")
                       ?? valueProvider(EnableDebugEnvVar)
                       ?? valueProvider(LegacyDebugEnvVar);

        if (!string.IsNullOrWhiteSpace(debugVal) && bool.TryParse(debugVal, out var debugParsed))
        {
            flags.EnableDebugFeatures = debugParsed;
        }

        return flags.EnforceProductionPolicy(environmentName);
    }

    /// <summary>
    /// Turns dev and debug features off in a build without them (<see cref="DevFeaturesNotInBuild"/>,
    /// <see cref="DebugFeaturesNotInBuild"/>) and dev features in the Production environment (fail closed,
    /// <see cref="DevFeaturesRefusedInProduction"/>).
    /// </summary>
    public BackendFeatureFlags EnforceProductionPolicy(string? environmentName)
    {
        var env = environmentName
                  ?? Environment.GetEnvironmentVariable(AspNetCoreEnvVar)
                  ?? Environment.GetEnvironmentVariable(DotNetEnvVar);
        if (EnableDevFeatures && !HeimdallBuild.DevFeatures)
        {
            EnableDevFeatures = false;
            DevFeaturesNotInBuild = true;
        }
        if (EnableDebugFeatures && !HeimdallBuild.DevFeatures)
        {
            EnableDebugFeatures = false;
            DebugFeaturesNotInBuild = true;
        }
        if (EnableDevFeatures && string.Equals(env, "Production", StringComparison.OrdinalIgnoreCase))
        {
            EnableDevFeatures = false;
            DevFeaturesRefusedInProduction = true;
        }
        return this;
    }

    public static bool IsTruthy(string value)
    {
        if (bool.TryParse(value, out var b))
            return b;

        var trimmed = value.Trim();
        return trimmed == "1" ||
               string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(trimmed, "enabled", StringComparison.OrdinalIgnoreCase);
    }
}
