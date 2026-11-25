namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public enum BrowserKind
{
    Edge,
    Chrome,
    Chromium
}

/// <summary>A Chromium-family browser executable.</summary>
public sealed record BrowserInfo(string Path, BrowserKind Kind);

/// <summary>Finds a Chromium-family browser (Edge, Chrome, Chromium).</summary>
public interface IBrowserLocator
{
    /// <summary>
    /// The configured <paramref name="explicitPath"/> when it is one of the <see cref="Candidates"/> (a standard
    /// install location) and exists, otherwise the first installed browser in the order Edge, Chrome, Chromium (or
    /// the preferred family first). Null when none is found, and when <paramref name="explicitPath"/> names any other
    /// file: a remote PLUGIN_CONTROL configure can set it, so it only chooses between the known browsers.
    /// </summary>
    BrowserInfo? Locate(string? explicitPath, BrowserPreference preference);

    /// <summary>Paths probed (for the error message when nothing is found).</summary>
    IReadOnlyList<string> Candidates(BrowserPreference preference);

    /// <summary>Whether <paramref name="path"/> is one of the standard browser locations (installed or not).</summary>
    bool IsKnownLocation(string path);
}

public sealed class BrowserLocator : IBrowserLocator
{
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly bool _isWindows;

    public BrowserLocator() : this(File.Exists, Environment.GetEnvironmentVariable, OperatingSystem.IsWindows())
    {
    }

    public BrowserLocator(Func<string, bool> fileExists, Func<string, string?> getEnvironmentVariable, bool isWindows)
    {
        _fileExists = fileExists;
        _getEnvironmentVariable = getEnvironmentVariable;
        _isWindows = isWindows;
    }

    public BrowserInfo? Locate(string? explicitPath, BrowserPreference preference)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            // Never any other file (review sweep-09): the kind comes from the location, not from the file name.
            return FindCandidate(explicitPath) is { } known && _fileExists(known.Path) ? new BrowserInfo(known.Path, known.Kind) : null;
        }

        foreach (var (path, kind) in OrderedCandidates(preference))
        {
            if (_fileExists(path)) return new BrowserInfo(path, kind);
        }
        return null;
    }

    public IReadOnlyList<string> Candidates(BrowserPreference preference) => OrderedCandidates(preference).Select(c => c.Path).ToList();

    public bool IsKnownLocation(string path) => FindCandidate(path) != null;

    /// <summary>The candidate <paramref name="path"/> names: same text (Windows: any case, '/' or '\'), no normalisation of '..'.</summary>
    private (string Path, BrowserKind Kind)? FindCandidate(string path)
    {
        string wanted = Normalize(path);
        var comparison = _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in OrderedCandidates(BrowserPreference.Auto))
        {
            if (string.Equals(Normalize(candidate.Path), wanted, comparison)) return candidate;
        }
        return null;
    }

    private string Normalize(string path)
    {
        string trimmed = path.Trim().Trim('"').Trim();
        return _isWindows ? trimmed.Replace('/', '\\') : trimmed;
    }

    /// <summary>
    /// Windows: whether <paramref name="imagePath"/> (a full path, as Windows reports a process image) is msedge.exe or
    /// chrome.exe under Program Files or Program Files (x86), which only administrators can write. The tray starts only
    /// such a browser from the agent's launch spec, and only such a browser gets the terminal token from the agent.
    /// </summary>
    public static bool IsProgramFilesBrowser(string imagePath, Func<string, string?> getEnvironmentVariable)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return false;
        string path = imagePath.Trim().Replace('/', '\\');
        if (path.Contains("\\..\\", StringComparison.Ordinal)) return false;
        string name = path[(path.LastIndexOf('\\') + 1)..];
        if (!name.Equals("msedge.exe", StringComparison.OrdinalIgnoreCase) && !name.Equals("chrome.exe", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string variable in new[] { "ProgramFiles", "ProgramFiles(x86)" })
        {
            string? root = getEnvironmentVariable(variable)?.Trim().TrimEnd('\\');
            if (!string.IsNullOrEmpty(root) && path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static BrowserKind KindOf(string path)
    {
        string name = System.IO.Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        if (name.Contains("edge")) return BrowserKind.Edge;
        if (name.Contains("chromium")) return BrowserKind.Chromium;
        return BrowserKind.Chrome;
    }

    private IEnumerable<(string Path, BrowserKind Kind)> OrderedCandidates(BrowserPreference preference)
    {
        var all = (_isWindows ? WindowsCandidates() : UnixCandidates()).ToList();
        var preferred = preference switch
        {
            BrowserPreference.Edge => BrowserKind.Edge,
            BrowserPreference.Chrome => BrowserKind.Chrome,
            BrowserPreference.Chromium => BrowserKind.Chromium,
            _ => (BrowserKind?)null
        };
        return preferred == null ? all : all.Where(c => c.Kind == preferred).Concat(all.Where(c => c.Kind != preferred));
    }

    private IEnumerable<(string Path, BrowserKind Kind)> WindowsCandidates()
    {
        string? pf86 = _getEnvironmentVariable("ProgramFiles(x86)");
        string? pf = _getEnvironmentVariable("ProgramFiles");
        string? local = _getEnvironmentVariable("LOCALAPPDATA");
        IEnumerable<(string?, string, BrowserKind)> raw = new (string?, string, BrowserKind)[]
        {
            (pf86, @"Microsoft\Edge\Application\msedge.exe", BrowserKind.Edge),
            (pf, @"Microsoft\Edge\Application\msedge.exe", BrowserKind.Edge),
            (pf, @"Google\Chrome\Application\chrome.exe", BrowserKind.Chrome),
            (pf86, @"Google\Chrome\Application\chrome.exe", BrowserKind.Chrome),
            (local, @"Google\Chrome\Application\chrome.exe", BrowserKind.Chrome),
            (pf, @"Chromium\Application\chrome.exe", BrowserKind.Chromium),
            (local, @"Chromium\Application\chrome.exe", BrowserKind.Chromium)
        };
        // Joined with '\' explicitly so the candidates are the same when computed on another OS (tests).
        return raw.Where(r => !string.IsNullOrWhiteSpace(r.Item1))
            .Select(r => (r.Item1!.TrimEnd('\\') + "\\" + r.Item2, r.Item3));
    }

    private IEnumerable<(string Path, BrowserKind Kind)> UnixCandidates()
    {
        var fixedPaths = new (string, BrowserKind)[]
        {
            ("/usr/bin/microsoft-edge-stable", BrowserKind.Edge),
            ("/usr/bin/microsoft-edge", BrowserKind.Edge),
            ("/opt/microsoft/msedge/msedge", BrowserKind.Edge),
            ("/usr/bin/google-chrome-stable", BrowserKind.Chrome),
            ("/usr/bin/google-chrome", BrowserKind.Chrome),
            ("/opt/google/chrome/chrome", BrowserKind.Chrome),
            ("/usr/bin/chromium", BrowserKind.Chromium),
            ("/usr/bin/chromium-browser", BrowserKind.Chromium),
            ("/snap/bin/chromium", BrowserKind.Chromium)
        };
        foreach (var candidate in fixedPaths) yield return candidate;

        // Anything else on PATH (e.g. /usr/local/bin/chromium).
        string? path = _getEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(path)) yield break;
        foreach (var directory in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var (name, kind) in new[] { ("microsoft-edge", BrowserKind.Edge), ("google-chrome", BrowserKind.Chrome), ("chromium", BrowserKind.Chromium), ("chromium-browser", BrowserKind.Chromium) })
            {
                string candidate = directory.TrimEnd('/') + "/" + name;
                if (!fixedPaths.Any(f => f.Item1 == candidate)) yield return (candidate, kind);
            }
        }
    }
}
