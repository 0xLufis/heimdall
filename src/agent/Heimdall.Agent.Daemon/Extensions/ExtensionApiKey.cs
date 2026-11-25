namespace Heimdall.Agent.Daemon.Extensions;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Agent.Daemon.Infrastructure.Security;
using Microsoft.Extensions.Logging;

/// <summary>
/// The key every caller of the extension API presents (<c>X-Extension-Key</c> or <c>Authorization: Bearer</c>).
/// </summary>
public interface IExtensionApiKey
{
    /// <summary>
    /// The key in force: <c>ExtensionApiKey</c> from agent.json when set (it can change at runtime), otherwise the key
    /// resolved at start (<c>HEIMDALL_EXTENSION_KEY</c>, or the key file generated on the first start).
    /// </summary>
    string Current(AgentConfig config);

    /// <summary>Constant-time comparison of a presented key against <see cref="Current"/>.</summary>
    bool Matches(AgentConfig config, string? presentedKey);
}

/// <summary>
/// Resolves the extension API key. There is always one (review sweep-03): without a configured key the agent used to
/// serve every loopback caller, so any local process (and, before the host filter, a DNS-rebinding web page) could
/// inject inventory components, telemetry and events that the agent reports upstream as its own. A key is now
/// generated on the first start and kept in <c>&lt;state&gt;/extension-api.key</c>, readable by the service account
/// only (0600; SYSTEM, Administrators and the service account on Windows). Plugins with the <c>localapi</c>
/// capability receive it as <c>HEIMDALL_EXTENSION_KEY</c>, next to <c>HEIMDALL_AGENT_URL</c>.
/// </summary>
public sealed class ExtensionApiKey : IExtensionApiKey
{
    /// <summary>Environment variable that supplies the key explicitly.</summary>
    public const string EnvironmentVariable = "HEIMDALL_EXTENSION_KEY";

    /// <summary>File name of the generated key inside the state directory.</summary>
    public const string KeyFileName = "extension-api.key";

    private const int GeneratedKeyBytes = 32;
    private const int MinimumStoredLength = 16;

    private readonly string _resolved;

    private ExtensionApiKey(string resolved, string source)
    {
        _resolved = resolved;
        Source = source;
    }

    /// <summary>Where the start-time key came from: <c>environment</c>, <c>file</c>, <c>generated</c> or <c>ephemeral</c>.</summary>
    public string Source { get; }

    public string Current(AgentConfig config) =>
        string.IsNullOrEmpty(config.ExtensionApiKey) ? _resolved : config.ExtensionApiKey;

    public bool Matches(AgentConfig config, string? presentedKey)
    {
        if (string.IsNullOrEmpty(presentedKey)) return false;
        byte[] expected = Encoding.UTF8.GetBytes(Current(config));
        byte[] presented = Encoding.UTF8.GetBytes(presentedKey);
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }

    /// <summary>Resolves the key: the environment variable, else the key file, else a new key written to it. Never throws.</summary>
    public static ExtensionApiKey Resolve(Func<string, string?> getEnvironmentVariable, string keyFilePath, ILogger? logger = null)
    {
        string? fromEnvironment = getEnvironmentVariable(EnvironmentVariable)?.Trim();
        if (!string.IsNullOrEmpty(fromEnvironment)) return new ExtensionApiKey(fromEnvironment, "environment");

        try
        {
            if (File.Exists(keyFilePath))
            {
                string stored = File.ReadAllText(keyFilePath).Trim();
                if (stored.Length >= MinimumStoredLength) return new ExtensionApiKey(stored, "file");
                logger?.LogWarning("Extension API key file {Path} is empty or too short; generating a new key.", keyFilePath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning(ex, "Extension API key file {Path} could not be read; generating a new key.", keyFilePath);
        }

        string generated = Convert.ToBase64String(RandomNumberGenerator.GetBytes(GeneratedKeyBytes)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        try
        {
            RestrictedFile.Write(keyFilePath, Encoding.UTF8.GetBytes(generated + "\n"));
            logger?.LogInformation("Generated the extension API key in {Path}; extension API callers present it in X-Extension-Key.", keyFilePath);
            return new ExtensionApiKey(generated, "generated");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            logger?.LogError(ex, "The extension API key could not be written to {Path}; it is valid for this run only (plugins still receive it). Set {Variable} instead.", keyFilePath, EnvironmentVariable);
            return new ExtensionApiKey(generated, "ephemeral");
        }
    }
}
