namespace App.Infrastructure.Security;

using System;
using System.Security.Cryptography;
using System.Text;
using App.Shared.Entities;
using Microsoft.Extensions.Logging;

/// <summary>No configured signing key, and this environment does not allow a temporary one.</summary>
public sealed class SigningKeyUnavailableException(string message) : InvalidOperationException(message);

/// <summary>
/// The backend's single signing key for everything an agent must verify: queued agent commands
/// (<see cref="QueuedAgentCommand"/>) and plugin manifests. RSA-SHA256 with PKCS#1 v1.5 padding over
/// the UTF-8 payload, base64 encoded - what <c>ConfigurationService.VerifySignature</c> on the agent
/// checks against its <c>ServerPublicKey</c>.
/// </summary>
public interface ICommandSigner
{
    /// <summary>True when signing works (a configured key, or a temporary key where that is allowed).</summary>
    bool CanSign { get; }

    /// <summary>True when the key was generated at start-up (Development / Test without a configured key).</summary>
    bool IsTemporaryKey { get; }

    /// <summary>The public key agents configure as <c>ServerPublicKey</c> (PKCS#1 PEM).</summary>
    string PublicKeyPem { get; }

    /// <summary>Signs raw bytes. Throws <see cref="SigningKeyUnavailableException"/> when <see cref="CanSign"/> is false.</summary>
    byte[] SignData(byte[] data);

    /// <summary>Verifies a signature made by <see cref="SignData"/>.</summary>
    bool VerifyData(byte[] data, byte[] signature);

    /// <summary>Base64 signature over the UTF-8 bytes of a command payload.</summary>
    string SignPayload(string payload);
}

/// <summary>Helpers for queuing signed commands.</summary>
public static class CommandSignerExtensions
{
    /// <summary>Sets <see cref="QueuedAgentCommand.Signature"/> over the command's payload and returns the command.</summary>
    public static QueuedAgentCommand Sign(this ICommandSigner signer, QueuedAgentCommand command)
    {
        command.Signature = signer.SignPayload(command.Payload);
        return command;
    }
}

/// <summary>
/// RSA signer backed by <c>HEIMDALL_MASTER_PRIVATE_KEY</c> (PEM). Without that variable a temporary
/// RSA-2048 key is generated, which is accepted only where <c>allowTemporaryKey</c> is true
/// (Development / Test): agents cannot verify it after a backend restart.
/// </summary>
public sealed class CommandSigner : ICommandSigner, IDisposable
{
    /// <summary>Environment variable holding the PEM private key.</summary>
    public const string PrivateKeyEnvironmentVariable = "HEIMDALL_MASTER_PRIVATE_KEY";

    /// <summary>Size of the temporary key.</summary>
    private const int TemporaryKeyBits = 2048;

    private readonly RSA _rsa;
    private readonly bool _allowTemporaryKey;

    /// <param name="privateKeyPem">The configured key; null or empty generates a temporary one.</param>
    /// <param name="allowTemporaryKey">Whether signing with a temporary key is allowed (Development / Test).</param>
    /// <param name="logger">Receives the key status at construction.</param>
    public CommandSigner(string? privateKeyPem, bool allowTemporaryKey, ILogger? logger = null)
    {
        _allowTemporaryKey = allowTemporaryKey;
        _rsa = RSA.Create(TemporaryKeyBits);
        IsTemporaryKey = true;

        if (!string.IsNullOrWhiteSpace(privateKeyPem))
        {
            try
            {
                _rsa.ImportFromPem(privateKeyPem);
                IsTemporaryKey = false;
                logger?.LogInformation("Loaded the command signing key from {Variable}.", PrivateKeyEnvironmentVariable);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "{Variable} is not a valid PEM private key.", PrivateKeyEnvironmentVariable);
            }
        }

        if (IsTemporaryKey)
        {
            if (allowTemporaryKey)
            {
                logger?.LogWarning("{Variable} is not set: signing commands and plugins with a temporary key; agents cannot verify it after a restart.", PrivateKeyEnvironmentVariable);
            }
            else
            {
                logger?.LogError("{Variable} is not set: command and plugin signing is disabled in this environment; queuing agent commands answers 503.", PrivateKeyEnvironmentVariable);
            }
        }
    }

    /// <summary>Environments in which a temporary key may sign (nothing outlives a restart there).</summary>
    public static bool AllowsTemporaryKey(string? environmentName)
        => string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase)
           || string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase);

    /// <summary>Creates the signer from <c>HEIMDALL_MASTER_PRIVATE_KEY</c>.</summary>
    public static CommandSigner FromEnvironment(bool allowTemporaryKey, ILogger? logger = null)
        => new(Environment.GetEnvironmentVariable(PrivateKeyEnvironmentVariable), allowTemporaryKey, logger);

    /// <inheritdoc />
    public bool IsTemporaryKey { get; }

    /// <inheritdoc />
    public bool CanSign => !IsTemporaryKey || _allowTemporaryKey;

    /// <inheritdoc />
    public string PublicKeyPem => _rsa.ExportRSAPublicKeyPem();

    /// <inheritdoc />
    public byte[] SignData(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (!CanSign)
        {
            throw new SigningKeyUnavailableException(
                $"Refusing to sign: {PrivateKeyEnvironmentVariable} is not configured. A temporary key would stop verifying on agents after a backend restart.");
        }
        return _rsa.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    /// <inheritdoc />
    public bool VerifyData(byte[] data, byte[] signature)
    {
        try
        {
            return _rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public string SignPayload(string payload)
        => Convert.ToBase64String(SignData(Encoding.UTF8.GetBytes(payload ?? string.Empty)));

    /// <inheritdoc />
    public void Dispose() => _rsa.Dispose();
}
