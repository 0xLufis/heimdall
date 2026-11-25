namespace Heimdall.Agent.Daemon.Infrastructure.FileSystem;

using System;
using System.Collections.Generic;
using System.IO;

/// <summary>
/// The directories and files the agent never reads or reports (SECURITY_AND_COMPLIANCE.md section 5): browser
/// profiles and session stores, registry hives, shell histories, private keys and swap files.
/// <see cref="RecipeWatcherService"/>, the only part of the agent that reports files, neither descends into an
/// excluded directory nor hashes or reports an excluded file. Directories match by whole path segments, ignoring
/// case: <c>History</c> excludes a directory named History anywhere in the path, not <c>BatchHistory</c>.
/// </summary>
public static class SensitivePathFilter
{
    private static readonly char[] Separators = { '/', '\\' };

    private static readonly string[][] ExcludedDirectories =
    {
        // Browser profiles and session stores
        new[] { "AppData", "Local", "Google", "Chrome" },
        new[] { "AppData", "Local", "Microsoft", "Edge" },
        new[] { "AppData", "Roaming", "Mozilla" },
        new[] { "AppData", "Local", "BraveSoftware" },
        new[] { "AppData", "Local", "Opera Software" },
        new[] { ".config", "google-chrome" },
        new[] { ".config", "chromium" },
        new[] { ".mozilla" },
        new[] { "Cookies" },
        new[] { "History" },
        new[] { "Login Data" },
        new[] { "Web Data" },
        new[] { "Sessions" },
        // Operating system internals and profiles
        new[] { "Windows", "WinSxS" },
        new[] { "Windows", "System32", "config" },
        new[] { "Windows", "ServiceProfiles" },
        new[] { "Users", "Default" },
        // Developer stores
        new[] { "node_modules" },
        new[] { ".git" },
    };

    private static readonly HashSet<string> ExcludedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Shell histories
        ".bash_history", ".zsh_history", ".history", "ConsoleHost_history.txt",
        // SSH keys
        "id_rsa", "id_ed25519", "id_ecdsa", "known_hosts",
        // System hives and memory images
        "sam", "security", "system", "pagefile.sys", "hiberfil.sys", "swapfile.sys",
    };

    /// <summary>User registry hives with their transaction logs (<c>NTUSER.DAT.LOG1</c>, <c>UsrClass.dat.LOG2</c>, ...).</summary>
    private static readonly string[] ExcludedFileNamePrefixes = { "NTUSER.DAT", "UsrClass.dat" };

    /// <summary>Private keys.</summary>
    private static readonly HashSet<string> ExcludedExtensions = new(StringComparer.OrdinalIgnoreCase) { ".pem", ".key" };

    /// <summary>True when the file must be neither read nor reported: its name is excluded or it lies in an excluded directory.</summary>
    public static bool IsExcluded(string filePath) =>
        IsExcludedFileName(Path.GetFileName(filePath)) || IsExcludedDirectory(Path.GetDirectoryName(filePath) ?? string.Empty);

    /// <summary>True when the directory is, or lies below, an excluded directory.</summary>
    public static bool IsExcludedDirectory(string directoryPath)
    {
        string[] segments = directoryPath.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        foreach (var excluded in ExcludedDirectories)
        {
            for (int start = 0; start + excluded.Length <= segments.Length; start++)
            {
                if (SegmentsMatch(segments, start, excluded)) return true;
            }
        }
        return false;
    }

    /// <summary>True for an excluded file name (exact name, hive prefix or private-key extension).</summary>
    public static bool IsExcludedFileName(string fileName)
    {
        if (ExcludedFileNames.Contains(fileName) || ExcludedExtensions.Contains(Path.GetExtension(fileName))) return true;
        foreach (var prefix in ExcludedFileNamePrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static bool SegmentsMatch(string[] segments, int start, string[] excluded)
    {
        for (int i = 0; i < excluded.Length; i++)
        {
            if (!string.Equals(segments[start + i], excluded[i], StringComparison.OrdinalIgnoreCase)) return false;
        }
        return true;
    }
}
