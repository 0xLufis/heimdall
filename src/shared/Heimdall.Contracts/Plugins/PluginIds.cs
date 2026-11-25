namespace Heimdall.Contracts.Plugins;

using System;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// Plugin ids: lower-case slugs of ASCII letters, digits, <c>.</c>, <c>_</c> and <c>-</c>, starting with a letter or
/// digit, not ending with a dot, at most <see cref="MaxLength"/> characters, and not a Windows device name
/// (<c>con</c>, <c>nul</c>, <c>com1</c> ...). The agent names a directory of its own after the id (stored versions,
/// sandbox, data directory) and a systemd unit, so <c>.</c> and <c>..</c>, separators, and anything a file system or
/// systemd reads differently (a trailing dot, a device name, a second spelling in another case) are refused.
/// Used by the backend (registration) and the agent (install, load and every command or API that names a plugin).
/// </summary>
public static partial class PluginIds
{
    public const int MaxLength = 64;

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9._-]{0,62}[a-z0-9_-])?$", RegexOptions.CultureInvariant)]
    private static partial Regex SlugRegex();

    private static readonly string[] DeviceNames =
    {
        "con", "prn", "aux", "nul",
        "com0", "com1", "com2", "com3", "com4", "com5", "com6", "com7", "com8", "com9",
        "lpt0", "lpt1", "lpt2", "lpt3", "lpt4", "lpt5", "lpt6", "lpt7", "lpt8", "lpt9"
    };

    /// <summary>Why <paramref name="id"/> is not a plugin id, or null when it is one (exactly as written: no trimming, no case folding).</summary>
    public static string? Problem(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return "PluginId is required.";
        string shown = Shown(id);
        if (id.Length > MaxLength) return $"PluginId '{shown}' is longer than {MaxLength} characters.";
        if (!SlugRegex().IsMatch(id))
            return $"PluginId '{shown}' is not a plugin id: lower-case letters, digits, '.', '_' and '-' only, starting with a letter or digit and not ending with '.'.";
        string stem = id.Split('.')[0];
        if (Array.IndexOf(DeviceNames, stem) >= 0) return $"PluginId '{shown}' is a reserved device name on Windows.";
        return null;
    }

    public static bool IsValid(string? id) => Problem(id) == null;

    /// <summary>
    /// The id a caller means (trimmed and lower-cased: plugins are looked up case-insensitively), or null when that is
    /// not a valid plugin id. Use it for every id that comes from a command, an API route or a configuration key.
    /// </summary>
    public static string? Canonicalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        string candidate = id.Trim().ToLowerInvariant();
        return IsValid(candidate) ? candidate : null;
    }

    /// <summary>An id for messages and logs: control characters removed, cut to a readable length.</summary>
    public static string Shown(string? id)
    {
        if (string.IsNullOrEmpty(id)) return string.Empty;
        string text = new(id.Where(c => !char.IsControl(c)).ToArray());
        return text.Length > MaxLength + 16 ? Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(text, MaxLength + 16) + "..." : text;
    }
}
