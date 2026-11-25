namespace Heimdall.Agent.Daemon.Infrastructure.Persistence;

using System;
using System.IO;
using System.Runtime.InteropServices;

/// <summary>
/// The single definition of where the agent keeps its files.
/// <list type="bullet">
/// <item><b>Configuration</b> (<c>agent.json</c> and its backup): <c>HEIMDALL_CONFIG_DIR</c> when set (the packaged
/// Linux service sets <c>/var/lib/heimdall-agent/config</c>: the agent rewrites <c>agent.json</c> at runtime, and its unit
/// may not write <c>/etc</c>), otherwise <c>%ProgramData%\Heimdall</c> on Windows, <c>/etc/heimdall</c> on Linux, the install
/// directory when neither can be created (unchanged from earlier versions). When <c>HEIMDALL_CONFIG_DIR</c> moves the
/// configuration, an <c>agent.json</c> installed at the default location is adopted on the first start
/// (<see cref="InstalledConfigFile"/>).</item>
/// <item><b>State</b> (identity, session marker, crash record, pending notices, event outbox, spool and local API keys):
/// <c>HEIMDALL_STATE_DIR</c> when set, otherwise <c>%ProgramData%\Heimdall\state</c> / <c>/var/lib/heimdall</c>,
/// falling back to <c>&lt;config dir&gt;/state</c> and finally <c>&lt;install dir&gt;/state</c> - the first one that is writable.</item>
/// <item><b>Spool</b>: <c>HEIMDALL_SPOOL_DIR</c> when set, otherwise <c>&lt;install dir&gt;/telemetry_spool</c> as before,
/// falling back to <c>&lt;state dir&gt;/telemetry_spool</c> when the install directory is read-only (systemd
/// <c>ProtectSystem=strict</c> on the packaged Linux service) - the first one that is writable.</item>
/// </list>
/// State must live on a volume that survives a reboot. On machines with a write filter (UWF/EWF) the
/// state directory has to be excluded from the filter (or pointed at a persistent volume with
/// <c>HEIMDALL_STATE_DIR</c>), otherwise identity and session history are discarded with the overlay
/// (<c>infra/windows/oem/Set-HeimdallUwfExclusions.ps1</c>, run by <c>install-service.ps1</c>, adds the UWF exclusions).
/// </summary>
public sealed class AgentPaths
{
    public const string ConfigDirEnvVar = "HEIMDALL_CONFIG_DIR";
    public const string StateDirEnvVar = "HEIMDALL_STATE_DIR";
    public const string SpoolDirEnvVar = "HEIMDALL_SPOOL_DIR";
    public const string ConfigFileName = "agent.json";

    private AgentPaths(string configDirectory, string stateDirectory, string spoolDirectory, string? configDirectoryWarning,
        string? installedConfigFile = null)
    {
        ConfigDirectory = configDirectory;
        StateDirectory = stateDirectory;
        SpoolDirectory = spoolDirectory;
        ConfigDirectoryWarning = configDirectoryWarning;
        InstalledConfigFile = installedConfigFile;
    }

    public string ConfigDirectory { get; }
    public string StateDirectory { get; }
    public string SpoolDirectory { get; }

    /// <summary>Set when the preferred configuration directory could not be created and another one is used instead.</summary>
    public string? ConfigDirectoryWarning { get; }

    /// <summary>
    /// The platform's default <c>agent.json</c> when <c>HEIMDALL_CONFIG_DIR</c> moves the configuration elsewhere,
    /// otherwise null: adopted once while the configured directory holds no configuration yet.
    /// </summary>
    public string? InstalledConfigFile { get; }

    public string ConfigFile => Path.Combine(ConfigDirectory, ConfigFileName);
    public string IdentityFile => Path.Combine(StateDirectory, "identity.json");
    public string SessionMarkerFile => Path.Combine(StateDirectory, "session.json");
    public string CrashRecordFile => Path.Combine(StateDirectory, "crash.json");
    public string RecoveryNoticesFile => Path.Combine(StateDirectory, "recovery-notices.json");
    public string EventOutboxDirectory => Path.Combine(StateDirectory, "outbox");
    /// <summary>Recipe change events waiting for the backend (RecipeEventOutbox).</summary>
    public string RecipeOutboxDirectory => Path.Combine(StateDirectory, "recipe-outbox");

    /// <summary>Durable outbox of the agent's audit events (PLC writes of Lua plugins), delivered with the lifecycle outbox.</summary>
    public string AuditOutboxDirectory => Path.Combine(StateDirectory, "audit-outbox");
    public string CrashDumpDirectory => Path.Combine(SpoolDirectory, "crash_dumps");
    /// <summary>Data key of the spool encryption (DPAPI-wrapped on Windows, 0600 on Linux).</summary>
    public string SpoolKeyFile => Path.Combine(StateDirectory, "spool.key");
    /// <summary>Generated key of the local HTTP API (when <c>HEIMDALL_LOCAL_API_KEY</c> is not set).</summary>
    public string LocalApiKeyFile => Path.Combine(StateDirectory, "local-api.key");
    /// <summary>Generated key of the extension API (when neither <c>ExtensionApiKey</c> nor <c>HEIMDALL_EXTENSION_KEY</c> is set).</summary>
    public string ExtensionApiKeyFile => Path.Combine(StateDirectory, Heimdall.Agent.Daemon.Extensions.ExtensionApiKey.KeyFileName);
    /// <summary>Nonces of accepted commands, kept until they expire (replay protection across restarts).</summary>
    public string CommandNonceFile => Path.Combine(StateDirectory, "command-nonces.json");
    /// <summary>Installed plugin bundles (current + previous version) and each plugin's data directory.</summary>
    public string PluginsDirectory => Path.Combine(StateDirectory, "plugins");

    /// <summary>Resolves the production layout for this machine. Never throws.</summary>
    public static AgentPaths Resolve() => Resolve(Environment.GetEnvironmentVariable, AppContext.BaseDirectory);

    /// <summary>
    /// Resolves the layout with the given environment lookup and install directory (tests, portable installs).
    /// Never throws.
    /// </summary>
    public static AgentPaths Resolve(Func<string, string?> getEnvironmentVariable, string baseDirectory)
    {
        string configDirectory = ResolveConfigDirectory(getEnvironmentVariable, baseDirectory, out var warning, out var installedConfigFile);

        var stateCandidates = new System.Collections.Generic.List<string>();
        string? stateFromEnvironment = getEnvironmentVariable(StateDirEnvVar);
        if (!string.IsNullOrWhiteSpace(stateFromEnvironment)) stateCandidates.Add(stateFromEnvironment.Trim());
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) stateCandidates.Add("/var/lib/heimdall");
        stateCandidates.Add(Path.Combine(configDirectory, "state"));
        stateCandidates.Add(Path.Combine(baseDirectory, "state"));
        string stateDirectory = FirstWritable(stateCandidates, stateCandidates[^1]);

        var spoolCandidates = new System.Collections.Generic.List<string>();
        string? spoolFromEnvironment = getEnvironmentVariable(SpoolDirEnvVar);
        if (!string.IsNullOrWhiteSpace(spoolFromEnvironment)) spoolCandidates.Add(spoolFromEnvironment.Trim());
        spoolCandidates.Add(Path.Combine(baseDirectory, "telemetry_spool"));
        spoolCandidates.Add(Path.Combine(stateDirectory, "telemetry_spool"));
        string spoolDirectory = FirstWritable(spoolCandidates, spoolCandidates[0]);

        return new AgentPaths(configDirectory, stateDirectory, spoolDirectory, warning, installedConfigFile);
    }

    private static string FirstWritable(System.Collections.Generic.IEnumerable<string> candidates, string fallback)
    {
        foreach (var candidate in candidates)
        {
            if (IsWritableDirectory(candidate)) return candidate;
        }
        return fallback;
    }

    /// <summary>
    /// The directory holding <c>agent.json</c>: <c>HEIMDALL_CONFIG_DIR</c>, else <c>%ProgramData%\Heimdall</c> /
    /// <c>/etc/heimdall</c>, or the install directory when that cannot be created. Has no side effect other
    /// than creating the directory.
    /// </summary>
    public static string ResolveConfigDirectory(out string? warning) => ResolveConfigDirectory(out warning, out _);

    /// <inheritdoc cref="ResolveConfigDirectory(out string?)"/>
    /// <param name="warning">Set when the preferred directory could not be created.</param>
    /// <param name="installedConfigFile">See <see cref="InstalledConfigFile"/>.</param>
    public static string ResolveConfigDirectory(out string? warning, out string? installedConfigFile) =>
        ResolveConfigDirectory(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, out warning, out installedConfigFile);

    private static string ResolveConfigDirectory(Func<string, string?> getEnvironmentVariable, string baseDirectory,
        out string? warning, out string? installedConfigFile)
    {
        warning = null;
        installedConfigFile = null;
        string defaultDirectory = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Heimdall")
            : Path.Combine("/etc", "heimdall");

        string? configured = getEnvironmentVariable(ConfigDirEnvVar);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            string directory = configured.Trim();
            try
            {
                Directory.CreateDirectory(directory);
                if (!string.Equals(Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar),
                        Path.GetFullPath(defaultDirectory).TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
                {
                    installedConfigFile = Path.Combine(defaultDirectory, ConfigFileName);
                }
                return directory;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                warning = $"Could not create config directory '{directory}' from {ConfigDirEnvVar} ({ex.GetType().Name}: {ex.Message}); using '{defaultDirectory}'. ";
            }
        }

        string configDirectory = defaultDirectory;
        if (!Directory.Exists(configDirectory))
        {
            try
            {
                Directory.CreateDirectory(configDirectory);
            }
            catch (Exception ex)
            {
                warning += $"Could not create config directory '{configDirectory}' ({ex.GetType().Name}: {ex.Message}); using '{baseDirectory}'.";
                configDirectory = baseDirectory;
            }
        }

        return configDirectory;
    }

    /// <summary>A self-contained layout under one root directory (tests, portable installs).</summary>
    public static AgentPaths ForRoot(string root)
    {
        return new AgentPaths(root, Path.Combine(root, "state"), Path.Combine(root, "telemetry_spool"), null);
    }

    /// <summary>True when the directory exists (or can be created) and a file can be created in it.</summary>
    public static bool IsWritableDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N"));
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
