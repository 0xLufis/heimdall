namespace Heimdall.Contracts.Sanitization;

using System;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// General string sanitizer providing CRLF neutralization, WQL/SQL query escaping,
/// and safe identifier enforcement.
/// </summary>
public static partial class StringSanitizer
{
    [GeneratedRegex(@"[\r\n\t]")]
    private static partial Regex CrlfRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9_\-\.]")]
    private static partial Regex UnsafeCharRegex();

    /// <summary>
    /// Strips carriage returns, line feeds, and tabs to prevent log and header injection.
    /// </summary>
    public static string StripCrlf(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        return CrlfRegex().Replace(input, " ").Trim();
    }

    /// <summary>
    /// Escapes string literals for safe inclusion in WMI / WQL queries.
    /// Replaces single backslashes with double backslashes and single quotes with escaped quotes.
    /// </summary>
    public static string EscapeWqlLiteral(string? input)
    {
        if (string.IsNullOrEmpty(input)) return string.Empty;
        return input.Replace("\\", "\\\\").Replace("'", "\\'");
    }

    /// <summary>
    /// <paramref name="text"/> cut to at most <paramref name="maxLength"/> UTF-16 code units without splitting a surrogate
    /// pair: a pair the limit falls inside is dropped whole. Half a pair is not text: PostgreSQL stores UTF-8, and Npgsql
    /// refuses to send a string with a lone surrogate (EncoderFallbackException), so the save of the row would fail.
    /// </summary>
    public static string Truncate(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfNegative(maxLength);
        if (text.Length <= maxLength) return text;
        int end = maxLength;
        if (end > 0 && char.IsHighSurrogate(text[end - 1]) && char.IsLowSurrogate(text[end])) end--;
        return text[..end];
    }

    /// <summary>
    /// Normalizes a string to a safe alphanumeric, hyphen, dot, and underscore token. A token of dots only
    /// (<c>.</c>, <c>..</c>) is a path segment of its own, so it becomes <paramref name="fallback"/> as well.
    /// </summary>
    public static string ToSafeToken(string? input, string fallback = "unknown")
    {
        if (string.IsNullOrWhiteSpace(input)) return fallback;
        string cleaned = UnsafeCharRegex().Replace(input, "_").Trim('_');
        return string.IsNullOrWhiteSpace(cleaned) || cleaned.All(c => c == '.') ? fallback : cleaned;
    }
}
