namespace Heimdall.Contracts.Configuration;

/// <summary>
/// What this build contains. Dev features (dev endpoints, the anonymous dev administrator, the agent's
/// simulation servers ...) and debug features (raw diagnostic / telemetry dumps, snapshot downloads, the
/// agent's diagnostic dump) are compiled in only when the <c>HeimdallDevFeatures</c> MSBuild property is
/// true, which defines <c>HEIMDALL_DEV</c> (<c>Directory.Build.props</c>: on for Debug, off for Release).
/// The runtime switches <c>HEIMDALL_ENABLE_DEV</c> and <c>HEIMDALL_ENABLE_DEBUG</c> are second gates inside such
/// builds; in a build without them they are ignored (<see cref="BackendFeatureFlags.DevFeaturesNotInBuild"/>,
/// <see cref="BackendFeatureFlags.DebugFeaturesNotInBuild"/> and their agent counterparts).
/// </summary>
public static class HeimdallBuild
{
    /// <summary>True when this assembly was compiled with <c>HEIMDALL_DEV</c>.</summary>
    public static bool DevFeatures =>
#if HEIMDALL_DEV
        true;
#else
        false;
#endif

    /// <summary>"dev" or "release": shown in start-up logs and the agent's local status.</summary>
    public static string Flavor => DevFeatures ? "dev" : "release";
}
