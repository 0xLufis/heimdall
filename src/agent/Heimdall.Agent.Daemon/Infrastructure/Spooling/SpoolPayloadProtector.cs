namespace Heimdall.Agent.Daemon.Infrastructure.Spooling;

using System;
using System.IO;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Agent.Daemon.Infrastructure.Security;
using Microsoft.Extensions.Logging;

/// <summary>
/// At-rest protection of spooled telemetry payloads (<c>SpoolEncryptionMode</c>).
/// </summary>
public interface ISpoolPayloadProtector
{
    /// <summary>The form stored in the spool for <paramref name="payload"/> under <paramref name="mode"/>.</summary>
    string Protect(string payload, string mode);

    /// <summary>
    /// The original payload of a stored record: encrypted records are decrypted, records written
    /// before encryption existed (plaintext JSON) are returned as they are.
    /// </summary>
    bool TryUnprotect(string stored, out string payload, out string? error);
}

/// <summary>
/// AES-256-GCM encryption of spool records with a per-machine data key.
/// <list type="bullet">
/// <item><b>Modes</b>: <c>AES_256_GCM</c> (default) and <c>DPAPI</c> encrypt; <c>Plaintext</c> stores the JSON as is.
/// Both encrypting modes use the same cipher; they differ only in name (the key is DPAPI-protected on
/// Windows in either mode).</item>
/// <item><b>Key</b>: 32 random bytes in <c>&lt;state dir&gt;/spool.key</c>, created on first use. On Windows
/// the file holds the key wrapped with DPAPI (machine scope, application entropy) and carries an
/// administrators-only ACL; on Linux it holds the raw key with mode 0600.</item>
/// <item><b>Record</b>: <c>hsenc1:</c> + base64(nonce[12] | tag[16] | ciphertext), with the associated data
/// <c>heimdall.spool.v1</c>. Spooled report JSON never starts with that prefix, so older plaintext
/// records are read unchanged, and encrypted records stay readable after switching to <c>Plaintext</c>
/// as long as the key file exists.</item>
/// </list>
/// A record that cannot be decrypted (key lost, tampered) is reported as invalid and set aside by the spooler.
/// </summary>
public sealed class SpoolPayloadProtector : ISpoolPayloadProtector
{
    /// <summary>Prefix marking an encrypted record (format version 1).</summary>
    public const string EncryptedPrefix = "hsenc1:";

    /// <summary>File name of the data key inside the state directory.</summary>
    public const string KeyFileName = "spool.key";

    /// <summary>Mode that stores records unencrypted.</summary>
    public const string PlaintextMode = "Plaintext";

    private const int KeySizeBytes = 32;
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private static readonly byte[] AssociatedData = Encoding.UTF8.GetBytes("heimdall.spool.v1");
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("Heimdall.Agent.SpoolKey.v1");

    private readonly string _keyFilePath;
    private readonly ILogger? _logger;
    private readonly object _keyLock = new();
    private byte[]? _key;

    /// <param name="keyFilePath">Location of the data key (normally <c>&lt;state dir&gt;/spool.key</c>).</param>
    /// <param name="logger">Receives key creation and failures.</param>
    public SpoolPayloadProtector(string keyFilePath, ILogger? logger = null)
    {
        _keyFilePath = keyFilePath;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Protect(string payload, string mode)
    {
        if (string.Equals(mode, PlaintextMode, StringComparison.OrdinalIgnoreCase))
        {
            return payload;
        }

        byte[] key = GetOrCreateKey();
        byte[] plain = Encoding.UTF8.GetBytes(payload);
        byte[] blob = new byte[NonceSizeBytes + TagSizeBytes + plain.Length];
        Span<byte> nonce = blob.AsSpan(0, NonceSizeBytes);
        Span<byte> tag = blob.AsSpan(NonceSizeBytes, TagSizeBytes);
        Span<byte> cipher = blob.AsSpan(NonceSizeBytes + TagSizeBytes);
        RandomNumberGenerator.Fill(nonce);
        using (var aes = new AesGcm(key, TagSizeBytes))
        {
            aes.Encrypt(nonce, plain, cipher, tag, AssociatedData);
        }
        return EncryptedPrefix + Convert.ToBase64String(blob);
    }

    /// <inheritdoc />
    public bool TryUnprotect(string stored, out string payload, out string? error)
    {
        error = null;
        if (!stored.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            payload = stored; // written in plaintext (Plaintext mode or before spool encryption existed)
            return true;
        }

        payload = string.Empty;
        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(stored.Substring(EncryptedPrefix.Length));
        }
        catch (FormatException)
        {
            error = "encrypted record is not valid base64";
            return false;
        }

        if (blob.Length < NonceSizeBytes + TagSizeBytes)
        {
            error = "encrypted record is truncated";
            return false;
        }

        byte[]? key = TryLoadKey(out string? keyError);
        if (key == null)
        {
            error = keyError ?? "spool key is not available";
            return false;
        }

        byte[] plain = new byte[blob.Length - NonceSizeBytes - TagSizeBytes];
        try
        {
            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(blob.AsSpan(0, NonceSizeBytes), blob.AsSpan(NonceSizeBytes + TagSizeBytes),
                blob.AsSpan(NonceSizeBytes, TagSizeBytes), plain, AssociatedData);
        }
        catch (CryptographicException)
        {
            error = "decryption failed (different key or tampered record)";
            return false;
        }

        payload = Encoding.UTF8.GetString(plain);
        return true;
    }

    private byte[] GetOrCreateKey()
    {
        lock (_keyLock)
        {
            if (_key != null) return _key;
            byte[]? existing = TryLoadKeyLocked(out string? loadError);
            if (existing != null) return existing;
            if (File.Exists(_keyFilePath))
            {
                // Never overwrite an existing key we cannot read: records encrypted with it would be lost.
                throw new CryptographicException($"Spool key {_keyFilePath} exists but is unusable: {loadError}");
            }

            byte[] key = RandomNumberGenerator.GetBytes(KeySizeBytes);
            RestrictedFile.Write(_keyFilePath, WrapKey(key));
            _logger?.LogInformation("Created spool encryption key {Path}.", _keyFilePath);
            _key = key;
            return key;
        }
    }

    private byte[]? TryLoadKey(out string? error)
    {
        lock (_keyLock)
        {
            return TryLoadKeyLocked(out error);
        }
    }

    private byte[]? TryLoadKeyLocked(out string? error)
    {
        error = null;
        if (_key != null) return _key;
        if (!File.Exists(_keyFilePath))
        {
            error = $"spool key {_keyFilePath} does not exist";
            return null;
        }

        try
        {
            byte[] key = UnwrapKey(File.ReadAllBytes(_keyFilePath));
            if (key.Length != KeySizeBytes)
            {
                error = $"spool key {_keyFilePath} has {key.Length} bytes, expected {KeySizeBytes}";
                return null;
            }
            _key = key;
            return key;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            error = $"spool key {_keyFilePath} could not be read: {ex.Message}";
            _logger?.LogError(ex, "Spool encryption key {Path} could not be read.", _keyFilePath);
            return null;
        }
    }

    private static byte[] WrapKey(byte[] key)
        => OperatingSystem.IsWindows() ? ProtectWithDpapi(key) : key;

    private static byte[] UnwrapKey(byte[] stored)
        => OperatingSystem.IsWindows() ? UnprotectWithDpapi(stored) : stored;

    [SupportedOSPlatform("windows")]
    private static byte[] ProtectWithDpapi(byte[] key)
        => ProtectedData.Protect(key, DpapiEntropy, DataProtectionScope.LocalMachine);

    [SupportedOSPlatform("windows")]
    private static byte[] UnprotectWithDpapi(byte[] stored)
        => ProtectedData.Unprotect(stored, DpapiEntropy, DataProtectionScope.LocalMachine);
}
