namespace App.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using App.Contracts.Security;

/// <summary>
/// Which settings of the agent configuration (<c>AgentConfig</c> in the agent daemon) an <c>UPDATE_CONFIG</c> may change
/// for a caller who holds only <c>EndpointConfigManagement</c>. The agent merges exactly the properties a payload names
/// (case-insensitively) and refuses only payloads that weaken its own command checks (<c>WeakensCommandSecurity</c>);
/// trust and transport anchors (server key, trusted CAs, backend URL, MQTT / TLS and authentication, plugin policy,
/// directories, extension API, encryption and PII switches) and every key not listed here need system administration.
/// </summary>
public static class AgentConfigUpdatePolicy
{
    /// <summary>The trust bundle property: allowed for endpoint managers only with the backend's own current bundle.</summary>
    public const string TrustBundleKey = "TrustedCaCertificatesPem";

    /// <summary>Operational settings an endpoint manager may change (property names of <c>AgentConfig</c>, any case).</summary>
    public static readonly IReadOnlySet<string> OperationalKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "HeartbeatIntervalSeconds", "HardwarePollIntervalSeconds", "SessionHeartbeatSeconds",
        "MaxSpoolDiskMb", "MaxMemoryMb", "MaxReportPayloadBytes", "WatchdogEnabled",
        "RecipeWatchDirectories", "RecipeChecksumAlgorithm",
        "PluginExecutionTimeoutSeconds", "PluginRestartBackoffSeconds", "PluginRestartBackoffMaxSeconds", "PluginMaxConsecutiveFailures",
        "DefaultExtensionTtlSeconds", "ExtensionPayloadMaxBytes",
        // Per-plugin enabled flag and configuration (as PLUGIN_CONTROL configure) and the PLC connections.
        "Plugins", "PlcDrivers",
        // Sent by the web app's command dialog (sampling interval); not an AgentConfig property, kept by the agent as is.
        "SamplingIntervalSeconds",
    };

    /// <summary>
    /// The keys of <paramref name="config"/> that need system administration: every key outside <see cref="OperationalKeys"/>,
    /// except <see cref="TrustBundleKey"/> when its value is exactly <paramref name="currentTrustBundlePem"/> (the same
    /// certificates; order and line endings do not matter), which the web app's "Load Heimdall bundle" sends.
    /// </summary>
    public static IReadOnlyList<string> RestrictedKeys(JsonObject config, string? currentTrustBundlePem) =>
        config.Where(property => !OperationalKeys.Contains(property.Key) &&
                                 !(string.Equals(property.Key, TrustBundleKey, StringComparison.OrdinalIgnoreCase) &&
                                   property.Value is JsonValue value && value.TryGetValue<string>(out var pem) &&
                                   SameCertificates(pem, currentTrustBundlePem)))
              .Select(property => property.Key)
              .ToList();

    /// <summary>True when both PEM bundles hold the same, non-empty set of certificates.</summary>
    public static bool SameCertificates(string? a, string? b)
    {
        static HashSet<string>? Thumbprints(string? pem)
        {
            if (string.IsNullOrWhiteSpace(pem)) return null;
            try
            {
                var certificates = CertificateChainValidator.ParsePemBundle(pem);
                try
                {
                    return certificates.Count == 0 ? null : certificates.Select(c => c.Thumbprint).ToHashSet(StringComparer.OrdinalIgnoreCase);
                }
                finally
                {
                    foreach (var certificate in certificates) certificate.Dispose();
                }
            }
            catch (CryptographicException)
            {
                return null;
            }
        }

        var left = Thumbprints(a);
        var right = Thumbprints(b);
        return left != null && right != null && left.SetEquals(right);
    }
}
