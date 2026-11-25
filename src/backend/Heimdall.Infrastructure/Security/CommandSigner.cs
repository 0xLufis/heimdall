namespace Heimdall.Infrastructure.Security;

using System;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.Extensions.Logging;

/// <summary>No configured signing key, and this environment does not allow a temporary one.</summary>
public sealed class SigningKeyUnavailableException(string message) : InvalidOperationException(message);

/// <summary>Helpers for queuing signed commands.</summary>
public static class CommandSignerExtensions
{
    /// <summary>
    /// Signs <paramref name="command"/> for the agent with <paramref name="targetMachineIdentifier"/>:
    /// sets a fresh nonce, the expiry (<paramref name="lifetime"/>, default
    /// <see cref="CommandEnvelope.DefaultLifetime"/>, issued at <see cref="QueuedAgentCommand.CreatedAt"/>),
    /// the target and <see cref="QueuedAgentCommand.EnvelopeSignature"/>; while
    /// <see cref="ICommandSigner.EmitsLegacySignatures"/> also the payload-only
    /// <see cref="QueuedAgentCommand.Signature"/> for agents that predate the envelope.
    /// Throws <see cref="ArgumentException"/> without a target and <see cref="SigningKeyUnavailableException"/>
    /// when the signer cannot sign.
    /// </summary>
    public static QueuedAgentCommand Sign(this ICommandSigner signer, QueuedAgentCommand command, string? targetMachineIdentifier, TimeSpan? lifetime = null)
    {
        if (string.IsNullOrWhiteSpace(targetMachineIdentifier))
        {
            throw new ArgumentException("The target client PC has not reported a machine identifier yet; a command cannot be bound to it.", nameof(targetMachineIdentifier));
        }
        var effectiveLifetime = lifetime ?? CommandEnvelope.DefaultLifetime;
        if (effectiveLifetime <= TimeSpan.Zero || effectiveLifetime > CommandEnvelope.MaxLifetime)
        {
            throw new ArgumentOutOfRangeException(nameof(lifetime), $"Command lifetime must be positive and at most {CommandEnvelope.MaxLifetime}.");
        }

        command.Type = CommandEnvelope.NormalizeType(command.Type);
        command.TargetMachineIdentifier = targetMachineIdentifier;
        command.Nonce = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(CommandEnvelope.NonceBytes));
        command.ExpiresAt = command.CreatedAt + effectiveLifetime;
        var envelope = CommandEnvelope.Canonicalize(command.Type, targetMachineIdentifier, command.Payload,
            command.CreatedAt.ToUnixTimeMilliseconds(), command.ExpiresAt.Value.ToUnixTimeMilliseconds(), command.Nonce);
        command.EnvelopeSignature = Convert.ToBase64String(signer.SignData(envelope));
        command.Signature = signer.EmitsLegacySignatures ? signer.SignPayload(command.Payload) : null;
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

    /// <summary>
    /// <c>false</c> stops emitting legacy payload-only signatures (default <c>true</c> during the
    /// compatibility window; set it once every agent verifies envelope signatures).
    /// </summary>
    public const string LegacySignaturesEnvironmentVariable = "HEIMDALL_LEGACY_COMMAND_SIGNATURES";

    /// <summary>Size of the temporary key.</summary>
    private const int TemporaryKeyBits = 2048;

    private readonly RSA _rsa;
    private readonly bool _allowTemporaryKey;

    /// <param name="privateKeyPem">The configured key; null or empty generates a temporary one.</param>
    /// <param name="allowTemporaryKey">Whether signing with a temporary key is allowed (Development / Test).</param>
    /// <param name="logger">Receives the key status at construction.</param>
    /// <param name="emitLegacySignatures">See <see cref="ICommandSigner.EmitsLegacySignatures"/>.</param>
    public CommandSigner(string? privateKeyPem, bool allowTemporaryKey, ILogger? logger = null, bool emitLegacySignatures = true)
    {
        _allowTemporaryKey = allowTemporaryKey;
        EmitsLegacySignatures = emitLegacySignatures;
        _rsa = RSA.Create(TemporaryKeyBits);
        IsTemporaryKey = true;

        if (!string.IsNullOrWhiteSpace(privateKeyPem))
        {
            try
            {
                _rsa.ImportFromPem(privateKeyPem);
                if (CanSignWith(_rsa))
                {
                    IsTemporaryKey = false;
                    logger?.LogInformation("Loaded the command signing key from {Variable}.", PrivateKeyEnvironmentVariable);
                }
                else
                {
                    // A PUBLIC KEY PEM (e.g. the agents' ServerPublicKey) imports without error but cannot sign: treat
                    // it as no key, so signing answers 503 instead of failing every command with a 500.
                    _rsa.Dispose();
                    _rsa = RSA.Create(TemporaryKeyBits);
                    logger?.LogError("{Variable} holds a public key without its private part; it cannot sign. Set the PEM private key.", PrivateKeyEnvironmentVariable);
                }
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

    /// <summary>True when <paramref name="rsa"/> holds a private key that produces a verifiable signature.</summary>
    private static bool CanSignWith(RSA rsa)
    {
        var probe = Encoding.UTF8.GetBytes("heimdall-command-signer-probe");
        try
        {
            var signature = rsa.SignData(probe, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return rsa.VerifyData(probe, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Environments in which a temporary key may sign (nothing outlives a restart there).</summary>
    public static bool AllowsTemporaryKey(string? environmentName)
        => string.Equals(environmentName, "Development", StringComparison.OrdinalIgnoreCase)
           || string.Equals(environmentName, "Test", StringComparison.OrdinalIgnoreCase);

    /// <summary>Creates the signer from <c>HEIMDALL_MASTER_PRIVATE_KEY</c>.</summary>
    public static CommandSigner FromEnvironment(bool allowTemporaryKey, ILogger? logger = null)
        => new(Environment.GetEnvironmentVariable(PrivateKeyEnvironmentVariable), allowTemporaryKey, logger,
            ParseLegacySignatures(Environment.GetEnvironmentVariable(LegacySignaturesEnvironmentVariable)));

    /// <summary>Unset or anything but <c>false</c> / <c>0</c> / <c>no</c> keeps legacy signatures on.</summary>
    public static bool ParseLegacySignatures(string? value) =>
        !(string.Equals(value?.Trim(), "false", StringComparison.OrdinalIgnoreCase)
          || value?.Trim() == "0"
          || string.Equals(value?.Trim(), "no", StringComparison.OrdinalIgnoreCase));

    /// <inheritdoc />
    public bool EmitsLegacySignatures { get; }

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
