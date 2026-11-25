using System.Text;

namespace Heimdall.Contracts.Security;

/// <summary>
/// The data a queued agent command's envelope signature covers (signature version 2). Signing the
/// payload alone let a captured signed payload be replayed, delivered to another machine or executed
/// as another command type with the same payload; the envelope binds all of them plus an expiry and
/// a single-use nonce. The backend (<c>CommandSigner</c>) and the agent (<c>CommandAuthenticator</c>)
/// both build the signed bytes with <see cref="Canonicalize"/>.
/// </summary>
public static class CommandEnvelope
{
    /// <summary>First line of the signed text; changes with any change of the layout below.</summary>
    public const string Header = "heimdall-command-v2";

    /// <summary>How long a queued command stays executable by default (offline agents get it on their next report).</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(3);

    /// <summary>Longest lifetime an agent accepts; a longer-lived envelope is rejected outright.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(7);

    /// <summary>Clock difference between backend and agent tolerated on issue and expiry checks.</summary>
    public static readonly TimeSpan MaxClockSkew = TimeSpan.FromMinutes(5);

    /// <summary>Random bytes per nonce (hex encoded).</summary>
    public const int NonceBytes = 16;

    /// <summary>
    /// UTF-8 bytes of
    /// <c>Header \n TYPE \n target \n issuedAtUnixMs \n expiresAtUnixMs \n nonce \n payload</c>.
    /// The type is trimmed and upper-cased (the agent parses it case-insensitively); type, target and
    /// nonce must not contain line breaks, which keeps the layout unambiguous with the payload last.
    /// </summary>
    public static byte[] Canonicalize(string type, string targetMachineIdentifier, string payload,
        long issuedAtUnixMs, long expiresAtUnixMs, string nonce)
    {
        var normalizedType = NormalizeType(type);
        foreach (var (name, value) in new[] { ("type", normalizedType), ("target", targetMachineIdentifier), ("nonce", nonce) })
        {
            if (string.IsNullOrEmpty(value) || value.AsSpan().IndexOfAny('\n', '\r') >= 0)
            {
                throw new ArgumentException($"Command envelope {name} must be non-empty and single-line.", name);
            }
        }

        var text = string.Join('\n', Header, normalizedType, targetMachineIdentifier,
            issuedAtUnixMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            expiresAtUnixMs.ToString(System.Globalization.CultureInfo.InvariantCulture),
            nonce, payload ?? string.Empty);
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>The command type as it is signed.</summary>
    public static string NormalizeType(string? type) => (type ?? string.Empty).Trim().ToUpperInvariant();
}
