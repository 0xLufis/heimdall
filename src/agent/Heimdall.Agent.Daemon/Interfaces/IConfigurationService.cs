namespace Heimdall.Agent.Daemon.Interfaces;

using Heimdall.Shared.Protos;

/// <summary>
/// Service contract for managing agent configuration, master policy, and cryptographic verification.
/// </summary>
public interface IConfigurationService
{
    /// <summary>
    /// The active agent configuration.
    /// </summary>
    AgentConfig Config { get; }

    /// <summary>
    /// Verifies an RSA-SHA256 (PKCS#1 v1.5) signature over <paramref name="data"/> against the configured
    /// <c>ServerPublicKey</c>. Without a key it fails (in dev builds outside the Production environment the switch
    /// <c>AllowUnsignedCommands</c> accepts it). Commands are authenticated by <c>CommandAuthenticator</c>, which uses this.
    /// </summary>
    bool VerifyServerSignature(byte[] data, string? signatureBase64);

    /// <summary>
    /// Updates configuration payload after validating a payload-only signature against the master public key.
    /// </summary>
    bool UpdateConfigSigned(string payload, string? signature);

    /// <summary>
    /// Merges and activates a configuration payload whose command was already authenticated
    /// (<c>CommandAuthenticator</c>); invalid configurations are rejected and leave the active one unchanged.
    /// </summary>
    bool ApplyAuthenticatedConfigUpdate(string payload);

    /// <summary>
    /// As <see cref="ApplyAuthenticatedConfigUpdate(string)"/>, and says why a payload was rejected (it names a setting this
    /// agent does not have, a value is invalid, it would weaken the command checks) so the command result can report it.
    /// </summary>
    bool ApplyAuthenticatedConfigUpdate(string payload, out string? problem)
    {
        bool applied = ApplyAuthenticatedConfigUpdate(payload);
        problem = applied ? null : "the configuration update was rejected";
        return applied;
    }

    /// <summary>
    /// Persists configuration to disk.
    /// </summary>
    void SaveConfig(AgentConfig config);
}
