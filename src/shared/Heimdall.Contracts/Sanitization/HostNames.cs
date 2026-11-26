namespace Heimdall.Contracts.Sanitization;

using System;
using System.Linq;

/// <summary>
/// Host names as Heimdall stores and certifies them (security review r10 A3-2: a client PC imported with host name
/// <c>*</c> got a wildcard serverAuth certificate through the first-label rule of the certificate issue). A host name is an
/// RFC 1123 name: labels of 1 to 63 letters, digits and hyphens, not starting or ending with a hyphen, separated by dots,
/// at most 253 characters, the last label not all digits (so <c>127.1</c> or <c>2130706433</c> are not names). No wildcard,
/// no underscore, no trailing dot, no white space. Every place a host name enters (client PC create, update and AD import,
/// agent reports, certificate issue) uses these rules.
/// </summary>
public static class HostNames
{
    /// <summary>The longest host name (RFC 1123 section 2.1).</summary>
    public const int MaxLength = 253;

    /// <summary>True when <paramref name="value"/> (exactly, no surrounding white space) is an RFC 1123 host name, one or more labels.</summary>
    public static bool IsDnsName(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxLength) return false;
        var labels = value.Split('.');
        return labels.All(IsLabel) && !labels[^1].All(char.IsAsciiDigit);
    }

    /// <summary>True when <paramref name="value"/> is a single RFC 1123 label (a computer name without a domain), not all digits.</summary>
    public static bool IsSingleLabel(string? value) => IsLabel(value) && !value!.All(char.IsAsciiDigit);

    /// <summary>True when <paramref name="value"/> is an IP literal (<see cref="IpAddressLiteral"/>) or an RFC 1123 host name.</summary>
    public static bool IsHostOrAddress(string? value) => IpAddressLiteral.IsValid(value) || IsDnsName(value);

    /// <summary>
    /// The trimmed host name when <paramref name="value"/> is one (<see cref="IsDnsName"/>), else null: for values that arrive
    /// from devices or directories, where a bad name is dropped rather than refused.
    /// </summary>
    public static string? NormalizeOrNull(string? value)
    {
        var text = value?.Trim();
        return IsDnsName(text) ? text : null;
    }

    private static bool IsLabel(string? label) =>
        label is { Length: > 0 and <= 63 }
        && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
        && label[0] != '-' && label[^1] != '-';
}
