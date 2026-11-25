namespace Heimdall.Contracts.Sanitization;

using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

/// <summary>
/// The agent-reported IP address of a client PC, which the web app puts into downloadable <c>.rdp</c> files and
/// <c>dwmrc://</c> links: only a plain IPv4 dotted quad (decimal, no leading zeros) or an IPv6 literal (no zone) is an
/// address. <see cref="IPAddress.TryParse(string?, out IPAddress?)"/> alone is too lenient ("10.1", octal "010.0.0.1",
/// "fe80::1%eth0"), and a value with line breaks or URI syntax would inject settings into the file or redirect the link.
/// </summary>
public static partial class IpAddressLiteral
{
    [GeneratedRegex(@"^(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)(\.(25[0-5]|2[0-4]\d|1\d\d|[1-9]?\d)){3}$")]
    private static partial Regex Ipv4Pattern();

    [GeneratedRegex(@"^[0-9A-Fa-f:.]+$")]
    private static partial Regex Ipv6Characters();

    /// <summary>The address in its normal form (IPv6 compressed, lower case), or null when <paramref name="value"/> is none.</summary>
    public static string? Normalize(string? value)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length > 45) return null;
        if (Ipv4Pattern().IsMatch(text)) return text;
        if (text.Contains(':', System.StringComparison.Ordinal) && Ipv6Characters().IsMatch(text) &&
            IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return address.ToString().ToLower(CultureInfo.InvariantCulture);
        }
        return null;
    }

    /// <summary>True when <paramref name="value"/> is an address (<see cref="Normalize"/>).</summary>
    public static bool IsValid(string? value) => Normalize(value) != null;
}
