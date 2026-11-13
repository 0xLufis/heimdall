namespace App.Agent.Daemon.Infrastructure.FileSystem;

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using App.Agent.Daemon.Interfaces;

/// <summary>
/// Record representing an identified physical automation asset, PLC project, or runtime configuration.
/// </summary>
public record DiscoveredProductionAsset(
    string FilePath,
    string FileName,
    string Extension,
    long SizeBytes,
    DateTime LastModifiedUtc,
    string Sha256Hash);

/// <summary>
/// Backwards-compatible alias for <see cref="DiscoveredProductionAsset"/>.
/// </summary>
public record DiscoveredIndustrialAsset(
    string FilePath,
    string FileName,
    string Extension,
    long SizeBytes,
    DateTime LastModifiedUtc,
    string Sha256Hash) : DiscoveredProductionAsset(FilePath, FileName, Extension, SizeBytes, LastModifiedUtc, Sha256Hash);

/// <summary>
/// Secure production file scanner with directory pruning of personal and PII directories.
/// Traverses automation runtime directories and computes streaming SHA-256 hashes for discovered physical assets.
/// </summary>
public sealed class SecureIndustrialFileScanner : ISecureIndustrialFileScanner
{
    // Allowed physical asset extensions: TwinCAT, Siemens TIA, Rockwell, CoDeSys, JSON/XML/YAML configs
    private static readonly HashSet<string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Beckhoff TwinCAT 2 & 3
        ".tszip", ".pro", ".tpy", ".tspproj", ".tmc", ".xti", ".plcproj",
        // Siemens TIA Portal & Step 7
        ".ap14", ".ap15", ".ap16", ".ap17", ".ap18", ".ap19",
        ".zal14", ".zal15", ".zal16", ".zal17", ".zal18", ".zal19",
        ".zap14", ".zap15", ".zap16", ".zap17", ".zap18", ".zap19",
        // Runtime Configurations & Recipes
        ".json", ".xml", ".ini", ".csv", ".yaml", ".yml", ".conf", ".cfg"
    };

    // STRICT BLACKLIST of directories to NEVER enter (PII, browser profiles, OS internals)
    private static readonly string[] BlacklistedDirectorySegments =
    {
        Path.Combine("AppData", "Local", "Google", "Chrome"),
        Path.Combine("AppData", "Local", "Microsoft", "Edge"),
        Path.Combine("AppData", "Roaming", "Mozilla"),
        Path.Combine("AppData", "Local", "BraveSoftware"),
        Path.Combine("AppData", "Local", "Opera Software"),
        ".config" + Path.DirectorySeparatorChar + "google-chrome",
        ".config" + Path.DirectorySeparatorChar + "chromium",
        ".mozilla",
        "node_modules",
        ".git",
        Path.Combine("Windows", "WinSxS"),
        Path.Combine("Windows", "System32", "config"),
        Path.Combine("Users", "Default"),
        "Cookies",
        "History",
        "Login Data",
        "Web Data",
        "Sessions"
    };

    // STRICT BLACKLIST of sensitive files (Never read, never hash)
    private static readonly HashSet<string> BlacklistedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "NTUSER.DAT",
        "NTUSER.DAT.LOG1",
        "NTUSER.DAT.LOG2",
        "UsrClass.dat",
        "UsrClass.dat.LOG1",
        ".bash_history",
        ".zsh_history",
        ".history",
        "id_rsa",
        "id_ed25519",
        "id_ecdsa",
        "known_hosts",
        "sam",
        "security",
        "system",
        "pagefile.sys",
        "hiberfil.sys",
        "swapfile.sys"
    };

    private const long MaxFileSizeBytes = 2L * 1024 * 1024 * 1024; // 2 GB threshold

    /// <summary>
    /// Recursively scans root paths, pruning blacklisted directories before descent.
    /// Computes streaming SHA256 hashes without allocating large files in memory.
    /// </summary>
    public IEnumerable<DiscoveredIndustrialAsset> ScanDirectory(string rootPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
            yield break;

        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0 && !ct.IsCancellationRequested)
        {
            var currentDir = stack.Pop();

            // 1. Prune Blacklisted Directories
            if (IsDirectoryBlacklisted(currentDir))
            {
                continue;
            }

            // 2. Discover Subdirectories (Safe from unauthorized access & symlink loops)
            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var dir in subDirs)
            {
                try
                {
                    var dirInfo = new DirectoryInfo(dir);
                    // Skip ReparsePoints (Symlinks / Junctions) to avoid circular traversal loops
                    if ((dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    stack.Push(dir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Vanished or unreadable directory: skip it.
                }
            }

            // 3. Discover Files in Current Directory
            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var filePath in files)
            {
                if (ct.IsCancellationRequested) yield break;

                var fileName = Path.GetFileName(filePath);
                var extension = Path.GetExtension(filePath);

                // Check Blacklisted File Names
                if (BlacklistedFileNames.Contains(fileName) || fileName.StartsWith("NTUSER.DAT", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                // Check Allowed Industrial Extensions
                if (!AllowedExtensions.Contains(extension))
                {
                    continue;
                }

                DiscoveredIndustrialAsset? asset = null;
                try
                {
                    var fileInfo = new FileInfo(filePath);
                    if (fileInfo.Length > MaxFileSizeBytes)
                    {
                        continue;
                    }

                    string sha256 = ComputeStreamingSha256(filePath, ct);

                    asset = new DiscoveredIndustrialAsset(
                        FilePath: filePath,
                        FileName: fileName,
                        Extension: extension.ToLowerInvariant(),
                        SizeBytes: fileInfo.Length,
                        LastModifiedUtc: fileInfo.LastWriteTimeUtc,
                        Sha256Hash: sha256
                    );
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Locked or access-restricted file: skip it, the next scan retries.
                }

                if (asset != null)
                {
                    yield return asset;
                }
            }
        }
    }

    /// <summary>
    /// Evaluates if a given path traverses any blacklisted directory segments.
    /// </summary>
    public static bool IsDirectoryBlacklisted(string dirPath)
    {
        if (string.IsNullOrWhiteSpace(dirPath))
            return false;

        var normalized = dirPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        foreach (var segment in BlacklistedDirectorySegments)
        {
            if (normalized.Contains(segment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Computes SHA256 using streaming buffers (zero full-file allocation).
    /// </summary>
    public static string ComputeStreamingSha256(string path, CancellationToken ct = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 64 * 1024, useAsync: false);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
