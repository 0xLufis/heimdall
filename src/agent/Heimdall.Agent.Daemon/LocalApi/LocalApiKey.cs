namespace Heimdall.Agent.Daemon.LocalApi;

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Security;
using Microsoft.Extensions.Logging;

/// <summary>Where the key that protects the agent's local HTTP API came from.</summary>
public enum LocalApiKeySource
{
    /// <summary><c>HEIMDALL_LOCAL_API_KEY</c> was set.</summary>
    Environment,
    /// <summary>An existing key file in the state directory was read.</summary>
    KeyFile,
    /// <summary>No key existed; a new one was generated and written to the state directory.</summary>
    Generated,
    /// <summary>A key was generated but could not be persisted; it is valid for this run only.</summary>
    Ephemeral
}

/// <summary>
/// The secret a caller of the agent's local HTTP API (dashboard, tray app, tooling) presents in
/// <see cref="LocalApiKey.HeaderName"/> to change state: configuration writes, report triggers, the
/// simulated ADS toggle and the diagnostic dump.
/// </summary>
public interface ILocalApiKey
{
    /// <summary>Where the key came from.</summary>
    LocalApiKeySource Source { get; }

    /// <summary>The key file (also when the key came from the environment and no file is used).</summary>
    string KeyFilePath { get; }

    /// <summary>Constant-time comparison of a presented key against the configured one.</summary>
    bool Matches(string? presentedKey);
}

/// <summary>
/// Resolves the local API key: <c>HEIMDALL_LOCAL_API_KEY</c> when set, otherwise the key file
/// <c>&lt;state dir&gt;/local-api.key</c>, generated on first start. The file is readable only by the
/// service account (0600 on Linux; SYSTEM, Administrators and the service account on Windows, with
/// inheritance from <c>%ProgramData%</c> removed), so only an administrator on the machine can use it.
/// </summary>
public sealed class LocalApiKey : ILocalApiKey
{
    /// <summary>Environment variable that supplies the key explicitly (containers, test VMs, MDM).</summary>
    public const string EnvironmentVariable = "HEIMDALL_LOCAL_API_KEY";

    /// <summary>Request header carrying the key.</summary>
    public const string HeaderName = "X-Heimdall-Local-Key";

    /// <summary>File name of the generated key inside the state directory.</summary>
    public const string KeyFileName = "local-api.key";

    /// <summary>Random bytes in a generated key (256 bits).</summary>
    private const int GeneratedKeyBytes = 32;

    /// <summary>Shortest key accepted without a warning.</summary>
    public const int RecommendedMinimumLength = 16;

    private readonly byte[] _keyBytes;

    private LocalApiKey(string key, LocalApiKeySource source, string keyFilePath)
    {
        _keyBytes = Encoding.UTF8.GetBytes(key);
        Source = source;
        KeyFilePath = keyFilePath;
    }

    /// <inheritdoc />
    public LocalApiKeySource Source { get; }

    /// <inheritdoc />
    public string KeyFilePath { get; }

    /// <inheritdoc />
    public bool Matches(string? presentedKey)
    {
        if (string.IsNullOrEmpty(presentedKey)) return false;
        byte[] presented = Encoding.UTF8.GetBytes(presentedKey);
        return CryptographicOperations.FixedTimeEquals(presented, _keyBytes);
    }

    /// <summary>Resolves the key for the production layout. Never throws.</summary>
    public static LocalApiKey Resolve(AgentPaths paths, ILogger? logger = null)
        => Resolve(System.Environment.GetEnvironmentVariable, paths.LocalApiKeyFile, logger);

    /// <summary>Resolves the key with the given environment lookup and key file (tests). Never throws.</summary>
    public static LocalApiKey Resolve(Func<string, string?> getEnvironmentVariable, string keyFilePath, ILogger? logger = null)
    {
        string? fromEnvironment = getEnvironmentVariable(EnvironmentVariable)?.Trim();
        if (!string.IsNullOrEmpty(fromEnvironment))
        {
            if (fromEnvironment.Length < RecommendedMinimumLength)
            {
                logger?.LogWarning("{Variable} is shorter than {Length} characters; use a random value.", EnvironmentVariable, RecommendedMinimumLength);
            }
            return new LocalApiKey(fromEnvironment, LocalApiKeySource.Environment, keyFilePath);
        }

        try
        {
            if (File.Exists(keyFilePath))
            {
                string stored = File.ReadAllText(keyFilePath).Trim();
                if (stored.Length >= RecommendedMinimumLength)
                {
                    RestrictExistingFile(keyFilePath);
                    return new LocalApiKey(stored, LocalApiKeySource.KeyFile, keyFilePath);
                }
                logger?.LogWarning("Local API key file {Path} is empty or too short; generating a new key.", keyFilePath);
            }
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Local API key file {Path} could not be read; generating a new key.", keyFilePath);
        }

        string generated = Base64UrlEncode(RandomNumberGenerator.GetBytes(GeneratedKeyBytes));
        try
        {
            WriteRestricted(keyFilePath, generated);
            return new LocalApiKey(generated, LocalApiKeySource.Generated, keyFilePath);
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Local API key could not be written to {Path}; the key is valid for this run only and nobody can read it. Set {Variable} instead.", keyFilePath, EnvironmentVariable);
            return new LocalApiKey(generated, LocalApiKeySource.Ephemeral, keyFilePath);
        }
    }

    private static string Base64UrlEncode(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void WriteRestricted(string path, string key)
        => RestrictedFile.Write(path, Encoding.UTF8.GetBytes(key + "\n"));

    private static void RestrictExistingFile(string path) => RestrictedFile.Restrict(path);
}
