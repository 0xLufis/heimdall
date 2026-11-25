namespace Heimdall.Agent.Daemon.Configuration;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Security;

/// <summary>Where the active configuration came from.</summary>
public enum ConfigOrigin
{
    /// <summary><c>agent.json</c> was valid.</summary>
    Primary,
    /// <summary><c>agent.json</c> was missing or damaged; the last known good copy (<c>agent.json.bak</c>) was restored.</summary>
    Backup,
    /// <summary><c>agent.json</c> was damaged and no usable backup existed; safe defaults are active.</summary>
    Defaults,
    /// <summary>No configuration has ever been written on this machine (not a recovery).</summary>
    FirstRun
}

/// <summary>Outcome of loading the agent configuration. Loading never throws.</summary>
public sealed record ConfigLoadResult(
    AgentConfig Config,
    ConfigOrigin Origin,
    FileDefect Defect,
    string? Detail,
    IReadOnlyList<ConfigIssue> Issues,
    string? QuarantinedCopy)
{
    /// <summary>True when the configuration on disk was unusable and something else had to be used.</summary>
    public bool Recovered => Origin is ConfigOrigin.Backup or ConfigOrigin.Defaults;

    /// <summary>Set when this start took over the configuration installed at this path (see <see cref="AgentConfigStore.InstalledPath"/>).</summary>
    public string? AdoptedFrom { get; init; }
}

/// <summary>
/// Reads and writes <c>agent.json</c> so that a hard power loss or BSOD cannot leave the agent without
/// a configuration.
/// <para>
/// <b>Write</b>: temp file in the same directory, flushed to disk, atomically swapped in; the previous
/// good file is kept as <c>agent.json.bak</c> (<see cref="AtomicFile"/>).
/// </para>
/// <para>
/// <b>Load</b>: the file must decode, parse as a JSON object and deserialize. If it is missing, empty,
/// zero-filled, truncated or malformed, the damaged file is moved aside
/// (<c>agent.json.corrupt-&lt;timestamp&gt;</c>), the last known good backup is restored, and only when
/// there is no usable backup do safe defaults apply. Out-of-range values are repaired by
/// <see cref="AgentConfigValidator.Repair"/>. Every one of these outcomes is returned to the caller
/// so it can be reported.
/// </para>
/// The file stays plain, hand-editable JSON: comments and trailing commas are tolerated and
/// properties the agent does not know are preserved on save. It holds credentials (PLC and broker
/// passwords, the extension API key, plugin secrets), so <c>agent.json</c> and its backup are kept readable
/// by the service account and administrators only (<see cref="RestrictedFile"/>).
/// </summary>
public sealed class AgentConfigStore
{
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    // One lock per file, shared by every store instance in the process.
    private static readonly ConcurrentDictionary<string, object> FileLocks = new(StringComparer.Ordinal);

    private readonly object _fileLock;

    /// <param name="path">The configuration file the agent reads and writes.</param>
    /// <param name="installedPath">
    /// A configuration installed elsewhere (the platform's default location when <c>HEIMDALL_CONFIG_DIR</c>
    /// moves the configuration): adopted while <paramref name="path"/> and its backup do not exist yet.
    /// </param>
    public AgentConfigStore(string path, string? installedPath = null)
    {
        Path = System.IO.Path.GetFullPath(path ?? throw new ArgumentNullException(nameof(path)));
        InstalledPath = string.IsNullOrWhiteSpace(installedPath) ? null : System.IO.Path.GetFullPath(installedPath);
        _fileLock = FileLocks.GetOrAdd(Path, _ => new object());
    }

    public string Path { get; }

    /// <summary>The configuration adopted on the first start in <see cref="Path"/>'s directory, or null.</summary>
    public string? InstalledPath { get; }

    public string BackupPath => AtomicFile.BackupPathFor(Path);

    /// <summary>
    /// Loads the configuration: primary file, else last known good backup, else safe defaults.
    /// </summary>
    /// <param name="environmentBackendUrl">Backend URL from the environment, applied when the file does not carry one.</param>
    public ConfigLoadResult Load(string? environmentBackendUrl = null)
    {
        lock (_fileLock)
        {
            var primary = TryReadConfig(Path, out var defect, out var detail, out var primaryBytes);
            if (primary != null)
            {
                var issues = AgentConfigValidator.Repair(primary);
                ApplyEnvironmentBackendUrl(primary, environmentBackendUrl);
                RestrictedFile.Restrict(Path); // installed or hand-copied with the default (world-readable) permissions
                RefreshBackup(primaryBytes);
                return new ConfigLoadResult(primary, ConfigOrigin.Primary, FileDefect.None, null, issues, null);
            }

            var backup = TryReadConfig(BackupPath, out var backupDefect, out var backupDetail, out var backupBytes);

            // A first start only when neither file exists: a backup that is there but damaged or unreadable means
            // the agent has run before, and its configuration must not be replaced by first-start defaults.
            if (defect == FileDefect.Missing && backupDefect == FileDefect.Missing)
            {
                if (AdoptInstalled(environmentBackendUrl) is { } adopted) return adopted;

                // Nothing was ever written here: first start on this machine.
                var fresh = new AgentConfig();
                ApplyEnvironmentBackendUrl(fresh, environmentBackendUrl);
                TryWrite(fresh, keepPreviousAsBackup: false, out _);
                return new ConfigLoadResult(fresh, ConfigOrigin.FirstRun, FileDefect.Missing, null, Array.Empty<ConfigIssue>(), null);
            }

            // The file is gone or unusable although the agent has run before.
            // A file that merely could not be opened (locked by an editor or a virus scanner, access
            // denied) is not proven damaged: it is neither moved aside nor overwritten, and while the backup is
            // unreadable nothing is written either: a new primary would make the next start "refresh" the
            // backup, the last copy of the real configuration, with whatever the primary then holds.
            bool mayRewrite = defect != FileDefect.Unreadable && backupDefect != FileDefect.Unreadable;
            string? quarantined = mayRewrite && defect != FileDefect.Missing ? AtomicFile.Quarantine(Path) : null;

            if (backup != null)
            {
                var issues = AgentConfigValidator.Repair(backup);
                ApplyEnvironmentBackendUrl(backup, environmentBackendUrl);
                if (mayRewrite)
                {
                    try
                    {
                        // Restore the primary from the good copy; the backup itself stays untouched.
                        WritePrivate(Path, backupBytes, keepPreviousAsBackup: false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Read-only location: the restored configuration is still used in memory.
                    }
                }
                return new ConfigLoadResult(backup, ConfigOrigin.Backup, defect, detail, issues, quarantined);
            }

            var safe = CreateRecoveryDefaults();
            ApplyEnvironmentBackendUrl(safe, environmentBackendUrl);
            if (mayRewrite)
            {
                // A damaged backup is kept aside for inspection before a new primary is written.
                if (backupDefect != FileDefect.Missing)
                {
                    string? backupCopy = AtomicFile.Quarantine(BackupPath);
                    quarantined ??= backupCopy;
                }
                TryWrite(safe, keepPreviousAsBackup: false, out _);
            }
            string? why = defect == FileDefect.Missing
                ? $"{System.IO.Path.GetFileName(Path)} is missing and {System.IO.Path.GetFileName(BackupPath)} is {RecoveryNotice.DefectName(backupDefect)} ({backupDetail ?? "no detail"})"
                : detail;
            return new ConfigLoadResult(safe, ConfigOrigin.Defaults, defect, why, Array.Empty<ConfigIssue>(), quarantined);
        }
    }

    /// <summary>
    /// First start in a configuration directory that <c>HEIMDALL_CONFIG_DIR</c> moved: takes over the
    /// configuration installed at <see cref="InstalledPath"/> (copied; the installed file stays as it is).
    /// Returns null when nothing is installed there. An installed configuration that cannot be read is not
    /// replaced by first-start defaults: the recovery defaults apply (fail closed) and nothing is written, so
    /// the next start tries again.
    /// </summary>
    private ConfigLoadResult? AdoptInstalled(string? environmentBackendUrl)
    {
        if (InstalledPath == null || string.Equals(InstalledPath, Path, StringComparison.Ordinal)) return null;

        var installed = TryReadConfig(InstalledPath, out var defect, out var detail, out var bytes);
        if (defect == FileDefect.Missing) return null;

        if (installed == null)
        {
            var safe = CreateRecoveryDefaults();
            ApplyEnvironmentBackendUrl(safe, environmentBackendUrl);
            return new ConfigLoadResult(safe, ConfigOrigin.Defaults, defect,
                $"installed configuration {InstalledPath} is {RecoveryNotice.DefectName(defect)} ({detail ?? "no detail"}) and was not adopted",
                Array.Empty<ConfigIssue>(), null);
        }

        try
        {
            WritePrivate(Path, bytes, keepPreviousAsBackup: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only location: used in memory; the next start adopts it again.
        }

        var issues = AgentConfigValidator.Repair(installed);
        ApplyEnvironmentBackendUrl(installed, environmentBackendUrl);
        return new ConfigLoadResult(installed, ConfigOrigin.Primary, FileDefect.None, null, issues, null) { AdoptedFrom = InstalledPath };
    }

    /// <summary>
    /// Durably persists a configuration. A healthy current file becomes the backup. Never throws.
    /// </summary>
    public bool TrySave(AgentConfig config, out string? error)
    {
        lock (_fileLock)
        {
            bool currentIsHealthy = TryReadConfig(Path, out _, out _, out _) != null;
            return TryWrite(config, keepPreviousAsBackup: currentIsHealthy, out error);
        }
    }

    /// <summary>
    /// The configuration used when both <c>agent.json</c> and its backup are unusable. Trust anchors
    /// and credentials cannot be recovered, so the defaults fail closed: no server key means every
    /// signed command is rejected, and the local extension API is restricted to loopback because its
    /// API key is gone too.
    /// </summary>
    public static AgentConfig CreateRecoveryDefaults() => new()
    {
        AllowUnsignedCommands = false,
        AllowUnsignedPlugins = false,
        RequireLoopbackForExtensions = true
    };

    /// <summary>Parses configuration text. Returns null and the defect when it is not a usable configuration.</summary>
    public static AgentConfig? TryParse(ReadOnlySpan<byte> bytes, out FileDefect defect, out string? detail)
    {
        defect = AtomicFile.InspectBytes(bytes, out detail);
        if (defect is FileDefect.Empty or FileDefect.ZeroFilled)
        {
            return null;
        }

        // Hand-edited files may be UTF-16 (PowerShell 5 redirection), so decode by byte-order mark
        // before judging the content; NUL bytes are only a torn write in the decoded text.
        string text;
        try
        {
            using var reader = new StreamReader(new MemoryStream(bytes.ToArray()), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex)
        {
            defect = FileDefect.Malformed;
            detail = ex.Message;
            return null;
        }

        int nul = text.IndexOf('\0');
        if (nul >= 0)
        {
            defect = FileDefect.Truncated;
            detail = $"NUL character at position {nul} (torn write)";
            return null;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            defect = FileDefect.Empty;
            detail = "file contains only whitespace";
            return null;
        }

        try
        {
            var config = JsonSerializer.Deserialize<AgentConfig>(text, ReadOptions);
            if (config == null)
            {
                defect = FileDefect.Malformed;
                detail = "document is the JSON literal null";
                return null;
            }

            defect = FileDefect.None;
            detail = null;
            return config;
        }
        catch (JsonException ex)
        {
            defect = LooksTruncated(text) ? FileDefect.Truncated : FileDefect.Malformed;
            detail = ex.Message;
            return null;
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException)
        {
            defect = FileDefect.Malformed;
            detail = ex.Message;
            return null;
        }
    }

    public static byte[] Serialize(AgentConfig config) =>
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(config, WriteOptions));

    private static AgentConfig? TryReadConfig(string path, out FileDefect defect, out string? detail, out byte[] bytes)
    {
        defect = AtomicFile.TryRead(path, out bytes, out detail);
        if (defect is FileDefect.Missing or FileDefect.Unreadable)
        {
            return null;
        }

        return TryParse(bytes, out defect, out detail);
    }

    private bool TryWrite(AgentConfig config, bool keepPreviousAsBackup, out string? error)
    {
        error = null;
        try
        {
            WritePrivate(Path, Serialize(config), keepPreviousAsBackup);
            return true;
        }
        catch (Exception ex)
        {
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Keeps <c>agent.json.bak</c> equal to the last configuration that loaded successfully, so a file
    /// edited by hand (which never went through <see cref="TrySave"/>) is also protected.
    /// </summary>
    private void RefreshBackup(byte[] primaryBytes)
    {
        try
        {
            if (File.Exists(BackupPath))
            {
                var existing = File.ReadAllBytes(BackupPath);
                if (existing.AsSpan().SequenceEqual(primaryBytes)) return;
            }
            WritePrivate(BackupPath, primaryBytes, keepPreviousAsBackup: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Read-only configuration directory: run without a backup rather than fail the start.
        }
    }

    /// <summary>
    /// Writes a configuration file readable by the service account only (0600 on Unix; on Windows the
    /// restricted ACL of <see cref="RestrictedFile"/>), including the backup a replace leaves behind, which
    /// keeps the permissions of the file it was.
    /// </summary>
    private static void WritePrivate(string path, byte[] content, bool keepPreviousAsBackup)
    {
        AtomicFile.Write(path, content, keepPreviousAsBackup, ownerOnly: true);
        RestrictedFile.Restrict(path);
        if (keepPreviousAsBackup && File.Exists(AtomicFile.BackupPathFor(path))) RestrictedFile.Restrict(AtomicFile.BackupPathFor(path));
    }

    private static void ApplyEnvironmentBackendUrl(AgentConfig config, string? environmentBackendUrl)
    {
        if (string.IsNullOrWhiteSpace(environmentBackendUrl)) return;
        if (!AgentConfigValidator.TryValidateBackendUrl(environmentBackendUrl, out _)) return;

        // The environment only fills in for a file that still carries the built-in default.
        if (string.Equals(config.BackendUrl, new AgentConfig().BackendUrl, StringComparison.Ordinal))
        {
            config.BackendUrl = environmentBackendUrl.Trim();
        }
    }

    private static bool LooksTruncated(string text)
    {
        string trimmed = text.TrimEnd();
        return trimmed.Length == 0 || trimmed[^1] is not ('}' or ']');
    }
}
