namespace Heimdall.Contracts.Security;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

/// <summary>
/// Device proof on an agent's HTTP calls to the backend (crash telemetry, recipe events, machine-raised tickets): a
/// signature with the private key of the agent's MQTT device certificate, so the call proves the device instead of the
/// fleet-wide shared agent key. mTLS is not available behind the reverse proxy, so the proof travels in headers:
/// <list type="bullet">
/// <item><see cref="CertificateHeader"/>: the device certificate, DER, base64;</item>
/// <item><see cref="TimestampHeader"/>: Unix time in seconds;</item>
/// <item><see cref="NonceHeader"/>: 16 random bytes, base64url, never reused;</item>
/// <item><see cref="SignatureHeader"/>: RSA-PSS with SHA-256 over <see cref="StringToSign"/>, base64.</item>
/// </list>
/// The signed text binds the method, the path and query from <c>/api/</c> on (a path prefix a reverse proxy strips does not
/// matter), the timestamp, the nonce and the SHA-256 of the body. The backend checks the certificate exactly as the MQTT
/// broker does, accepts a timestamp within <see cref="MaxClockSkew"/> and each nonce once.
/// </summary>
public static class DeviceRequestSignature
{
    public const string CertificateHeader = "X-Heimdall-Device-Certificate";
    public const string TimestampHeader = "X-Heimdall-Device-Timestamp";
    public const string NonceHeader = "X-Heimdall-Device-Nonce";
    public const string SignatureHeader = "X-Heimdall-Device-Signature";

    /// <summary>First line of the signed text (the scheme's version).</summary>
    public const string Scheme = "HEIMDALL-DEVICE-SIGNATURE-V1";

    /// <summary>How far the request's timestamp may be from the backend's clock, either way.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>The four headers, in order.</summary>
    public static readonly IReadOnlyList<string> Headers = new[] { CertificateHeader, TimestampHeader, NonceHeader, SignatureHeader };

    /// <summary>
    /// The path the signature covers: the URL's path from the first <c>/api/</c> segment on (the whole path when it has
    /// none), plus the query string as sent.
    /// </summary>
    public static string CanonicalPath(string absolutePath, string? query)
    {
        var path = string.IsNullOrEmpty(absolutePath) ? "/" : absolutePath;
        var api = path.IndexOf("/api/", StringComparison.OrdinalIgnoreCase);
        if (api > 0) path = path[api..];
        return string.IsNullOrEmpty(query) || query == "?" ? path : path + (query[0] == '?' ? query : "?" + query);
    }

    /// <summary>The text that is signed.</summary>
    public static string StringToSign(string method, string canonicalPath, long timestamp, string nonce, ReadOnlySpan<byte> body) =>
        string.Join('\n', Scheme, method.ToUpperInvariant(), canonicalPath, timestamp.ToString(CultureInfo.InvariantCulture), nonce,
            Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());

    /// <summary>The four headers for a request, signed with <paramref name="certificate"/>'s private key (RSA).</summary>
    /// <param name="certificate">The device certificate with its private key.</param>
    /// <param name="method">HTTP method.</param>
    /// <param name="requestUri">The absolute request URL.</param>
    /// <param name="body">The exact body bytes sent (empty for none).</param>
    /// <param name="now">The current time.</param>
    public static IReadOnlyDictionary<string, string> Sign(X509Certificate2 certificate, string method, Uri requestUri, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        ArgumentNullException.ThrowIfNull(requestUri);
        using var key = certificate.GetRSAPrivateKey() ?? throw new CryptographicException("The device certificate has no RSA private key.");
        var timestamp = now.ToUnixTimeSeconds();
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var text = StringToSign(method, CanonicalPath(requestUri.AbsolutePath, requestUri.Query), timestamp, nonce, body);
        var signature = key.SignData(Encoding.UTF8.GetBytes(text), HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        return new Dictionary<string, string>
        {
            [CertificateHeader] = Convert.ToBase64String(certificate.RawData),
            [TimestampHeader] = timestamp.ToString(CultureInfo.InvariantCulture),
            [NonceHeader] = nonce,
            [SignatureHeader] = Convert.ToBase64String(signature),
        };
    }

    /// <summary>Whether <paramref name="signature"/> is <paramref name="certificate"/>'s key's signature of the text.</summary>
    public static bool VerifySignature(X509Certificate2 certificate, string stringToSign, byte[] signature)
    {
        using var key = certificate.GetRSAPublicKey();
        if (key == null) return false;
        try
        {
            return key.VerifyData(Encoding.UTF8.GetBytes(stringToSign), signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
