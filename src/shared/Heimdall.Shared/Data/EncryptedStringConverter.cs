using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Security.Cryptography;
using System.Text;

namespace Heimdall.Shared.Data;

/// <summary>
/// Value converter for AES-256-GCM string encryption and decryption.
/// Used for sensitive database properties such as FloorPlan.SvgContent and SoftwareAsset.LicenseKey.
/// </summary>
public class EncryptedStringConverter : ValueConverter<string?, string?>
{
    public EncryptedStringConverter() : base(
        v => Encrypt(v),
        v => Decrypt(v))
    { }

    /// <summary>
    /// The same encryption for a non-nullable column (an empty string stays empty). Returns a plain
    /// <see cref="ValueConverter{TModel,TProvider}"/> so the model is identical to the inline converter it replaced.
    /// </summary>
    public static ValueConverter<string, string> CreateNonNull() => new(
        v => Encrypt(v) ?? string.Empty,
        v => Decrypt(v) ?? string.Empty);

    /// <summary>
    /// Encrypts plain text using AES-256-GCM.
    /// Payload structure: Nonce (12B) + Tag (16B) + CipherText (variable). Encoded as Base64.
    /// </summary>
    public static string? Encrypt(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText)) return plainText;
        byte[] key = GetEncryptionKey();
        // Fail closed: an encryption error propagates (the save fails) instead of storing the value in
        // clear text, which the previous catch-all did silently.
        byte[] plainBytes = Encoding.UTF8.GetBytes(plainText);
        byte[] nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);
        byte[] tag = new byte[16];
        byte[] cipherText = new byte[plainBytes.Length];

        using var aesGcm = new AesGcm(key, 16);
        aesGcm.Encrypt(nonce, plainBytes, cipherText, tag);

        byte[] result = new byte[nonce.Length + tag.Length + cipherText.Length];
        Buffer.BlockCopy(nonce, 0, result, 0, nonce.Length);
        Buffer.BlockCopy(tag, 0, result, nonce.Length, tag.Length);
        Buffer.BlockCopy(cipherText, 0, result, nonce.Length + tag.Length, cipherText.Length);

        return Convert.ToBase64String(result);
    }

    /// <summary>
    /// Decrypts AES-256-GCM Base64 payload.
    /// Falls back to unencrypted text if payload format is invalid or decryption fails.
    /// </summary>
    public static string? Decrypt(string? encryptedText)
    {
        if (string.IsNullOrEmpty(encryptedText)) return encryptedText;
        byte[] key = GetEncryptionKey();
        try
        {
            byte[] encryptedBytes = Convert.FromBase64String(encryptedText);
            if (encryptedBytes.Length < 28) return encryptedText; // 12 nonce + 16 tag minimum

            byte[] nonce = new byte[12];
            byte[] tag = new byte[16];
            byte[] cipherText = new byte[encryptedBytes.Length - 28];

            Buffer.BlockCopy(encryptedBytes, 0, nonce, 0, 12);
            Buffer.BlockCopy(encryptedBytes, 12, tag, 0, 16);
            Buffer.BlockCopy(encryptedBytes, 28, cipherText, 0, cipherText.Length);

            byte[] plainBytes = new byte[cipherText.Length];
            using var aesGcm = new AesGcm(key, 16);
            aesGcm.Decrypt(nonce, cipherText, tag, plainBytes);

            return Encoding.UTF8.GetString(plainBytes);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            // Not Base64 or not our ciphertext: a value stored before encryption was enabled, read as plain text.
            return encryptedText;
        }
    }

    private static byte[] GetEncryptionKey()
    {
        string? envKey = Environment.GetEnvironmentVariable("HEIMDALL_ENCRYPTION_KEY");
        if (!string.IsNullOrEmpty(envKey))
        {
            if (envKey.Length < 32)
            {
                throw new InvalidOperationException("CRITICAL SECURITY ERROR: HEIMDALL_ENCRYPTION_KEY must be at least 32 characters long.");
            }
            return SHA256.HashData(Encoding.UTF8.GetBytes(envKey));
        }

        string? env = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        bool isExplicitProdOrStaging = string.Equals(env, "Production", StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(env, "Staging", StringComparison.OrdinalIgnoreCase);

        bool isTestHost = AppDomain.CurrentDomain.FriendlyName.Contains("testhost", StringComparison.OrdinalIgnoreCase);

        if (isExplicitProdOrStaging || (!isTestHost && !string.Equals(env, "Development", StringComparison.OrdinalIgnoreCase) && !string.Equals(env, "Test", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("CRITICAL SECURITY ERROR: HEIMDALL_ENCRYPTION_KEY must be configured via environment in non-development environments.");
        }

        // Development/Test fallback key with explicit security warning
        return SHA256.HashData(Encoding.UTF8.GetBytes("Heimdall_AES256_GCM_DevSecretKey_32B"));
    }
}
