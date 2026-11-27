using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Interfaces;

namespace Heimdall.Agent.Daemon;


/// <summary>
/// Strong configuration model for the edge daemon agent.
/// Encapsulates master security governance, telemetry egress limits,
/// hardware polling cadence, and plugin sandbox policies.
/// </summary>
public class AgentConfig
{
    /// <summary>
    /// Semantic version of the configuration schema manifest.
    /// </summary>
    public string ConfigSchemaVersion { get; set; } = "1.0.0";

    // Connectivity
    /// <summary>
    /// Upstream Heimdall backend base URL for HTTP calls (telemetry itself goes over MQTT).
    /// </summary>
    public string BackendUrl { get; set; } = "http://localhost:5001";

    /// <summary>
    /// Authentication scheme for communicating with backend ('NoAuth', 'HeimdallCert', 'UserCert').
    /// </summary>
    public string AuthType { get; set; } = "NoAuth";

    /// <summary>
    /// Client certificate for <c>AuthType</c> <c>HeimdallCert</c> / <c>UserCert</c>, with its private key: a PKCS#12
    /// file (<c>.pfx</c> / <c>.p12</c>, password in <see cref="ClientCertificatePassword"/>) or a PEM certificate whose
    /// key is in the same file or in <see cref="ClientCertificateKeyPath"/>.
    /// </summary>
    public string? ClientCertificatePath { get; set; }

    /// <summary>Password of the PKCS#12 file, or of an encrypted PEM key, in <see cref="ClientCertificatePath"/>.</summary>
    public string? ClientCertificatePassword { get; set; }

    /// <summary>PEM private key of a PEM <see cref="ClientCertificatePath"/> kept in a separate file.</summary>
    public string? ClientCertificateKeyPath { get; set; }

    /// <summary>
    /// <c>UserCert</c> on Windows without <see cref="ClientCertificatePath"/>: the thumbprint of the certificate in
    /// <c>LocalMachine\My</c> to present. Unset: the newest certificate with the client-authentication usage issued
    /// by a CA of <see cref="TrustedCaCertificatesPem"/>.
    /// </summary>
    public string? ClientCertificateThumbprint { get; set; }

    /// <summary>
    /// Server RSA public key in PEM, XML, or SubjectPublicKeyInfo format for verifying signed commands.
    /// </summary>
    public string? ServerPublicKey { get; set; }

    /// <summary>
    /// PEM bundle of the CA certificates the agent trusts for plugin signatures (Heimdall root /
    /// intermediate and, for AD-issued user certificates, the AD CA chain). Download it from
    /// <c>GET /api/v1/certificatemanagement/trust-bundle</c>. Outside dev mode a plugin is installed
    /// only when its user signature and the server countersignature both chain to these CAs.
    /// </summary>
    public string? TrustedCaCertificatesPem { get; set; }

    /// <summary>
    /// TLS to the MQTT broker, independent of client-certificate authentication. The broker certificate must match the
    /// host name and be the one <see cref="MqttTrustedBrokerCertificatesPem"/> pins, or else be issued by a Heimdall CA of
    /// <see cref="TrustedCaCertificatesPem"/> (a bundle that does not mark the Heimdall CA accepts any of its CAs, with a
    /// warning), or pass the operating system's trust store when there is no bundle (<c>MqttBrokerTrust</c>). Without an
    /// explicit port (<c>MQTT_BROKER_PORT</c>) the agent then connects to 8883. The environment variable
    /// <c>MQTT_USE_TLS</c> (true/false) overrides it. <c>AuthType</c> <c>HeimdallCert</c> / <c>UserCert</c> with a client
    /// certificate implies TLS.
    /// </summary>
    public bool MqttUseTls { get; set; }

    /// <summary>
    /// PEM certificates the MQTT broker's TLS certificate must be, or chain to, instead of a Heimdall-issued one: for a
    /// broker whose certificate an enterprise or public CA issued. A trust anchor: set it in agent.json (or by a system
    /// administrator's configuration update).
    /// </summary>
    public string? MqttTrustedBrokerCertificatesPem { get; set; }

    /// <summary>
    /// The MQTT device certificate the Heimdall CA issued for this agent's own key (<c>&lt;state&gt;/mqtt/device-key.pem</c>,
    /// generated on the host, never sent anywhere), PEM, leaf first. Public data: the backend sends it in a signed
    /// configuration update when an administrator issues it (<c>POST /api/v1/CertificateManagement/mqtt-device</c>). With
    /// it the agent connects over TLS to <see cref="MqttTlsPort"/> and proves its device identity with the certificate
    /// instead of the shared agent key (<c>MqttDeviceCertificateStore</c>).
    /// </summary>
    public string? MqttClientCertificatePem { get; set; }

    /// <summary>
    /// Port of the broker's TLS listener for client certificates (default 8883; <c>MQTT_TLS_PORT</c> overrides it).
    /// </summary>
    public int? MqttTlsPort { get; set; }

    // Master Governance & Encryption Template Flags
    /// <summary>
    /// Enforces hardware-bound key derivation for local encrypted secrets.
    /// </summary>
    public bool EnforceHardwareBinding { get; set; } = true;

    /// <summary>
    /// Spool storage encryption cipher ('AES_256_GCM', 'DPAPI', 'Plaintext').
    /// </summary>
    public string SpoolEncryptionMode { get; set; } = "AES_256_GCM";

    /// <summary>
    /// Encrypts in-flight telemetry payloads end-to-end.
    /// </summary>
    public bool TelemetryPayloadEncryption { get; set; } = false;

    /// <summary>
    /// Master policy toggle allowing or prohibiting remote diagnostic/shell commands.
    /// </summary>
    public bool AllowRemoteExecution { get; set; } = true;

    /// <summary>
    /// Development builds only, outside the Production environment: without <c>ServerPublicKey</c>, accept
    /// unsigned commands. Release builds and the Production environment ignore it (every command without a
    /// server key is rejected).
    /// </summary>
    public bool AllowUnsignedCommands { get; set; } = false;

    /// <summary>
    /// Accepts commands that carry only the legacy payload-only signature (no envelope binding type,
    /// target, expiry and nonce). Off by default; turn it on only while this agent must take commands
    /// from a backend that predates envelope signatures. Such commands can be replayed.
    /// </summary>
    public bool AllowLegacyCommandSignatures { get; set; } = false;

    // PiiScrubberStrictLevel was removed: nothing read it after the process secret scrubber and the file system scanner
    // were deleted. Files that still contain it load unchanged and keep it as an unknown property (ExtensionData); a remote
    // update that names it is refused like any unknown key.

    // Performance & Limits
    // MaxNetworkEgressBytesPerSec, DeltaEvaluationAlgorithm and DeadbandTolerancePercentage were removed
    // with the unwired egress throttler and deadband evaluator; files that still contain them load
    // unchanged and keep them as unknown properties (ExtensionData).
    /// <summary>
    /// Maximum disk space allocated to local offline telemetry spooling in megabytes.
    /// </summary>
    public int MaxSpoolDiskMb { get; set; } = 500;

    /// <summary>
    /// Maximum allowable process memory usage in megabytes before garbage collection or alerting triggers.
    /// </summary>
    public int MaxMemoryMb { get; set; } = 512;

    /// <summary>
    /// Health check heartbeat interval in seconds.
    /// </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 10;

    /// <summary>
    /// Polling interval for stable hardware and OS inventory metrics in seconds.
    /// </summary>
    public int HardwarePollIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// Enables or disables the internal supervisor watchdog monitoring service.
    /// </summary>
    public bool WatchdogEnabled { get; set; } = true;

    /// <summary>
    /// Directory paths monitored by the real-time recipe and production config watcher.
    /// </summary>
    public List<string> RecipeWatchDirectories { get; set; } = new() { "recipes", "cnc_programs" };

    /// <summary>
    /// Cryptographic hashing algorithm for recipe drift detection.
    /// </summary>
    public string RecipeChecksumAlgorithm { get; set; } = "SHA256";

    // Plugin & Extension Architecture
    /// <summary>
    /// Runtime environment descriptor ('Production' or 'Development').
    /// </summary>
    public string Environment { get; set; } = "Production";

    /// <summary>
    /// Development builds only, outside the Production environment: install, load and run plugins without the double
    /// signature (plugin dev mode, which the Development and Test environments have without this switch). Release builds
    /// and the Production environment ignore it. A remote configuration update cannot turn it on.
    /// </summary>
    public bool AllowUnsignedPlugins { get; set; } = false;

    /// <summary>
    /// API authentication key required for third-party local extension submissions.
    /// </summary>
    public string ExtensionApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Directory containing installed agent plugins.
    /// </summary>
    public string PluginsDirectory { get; set; } = "plugins";

    /// <summary>
    /// Directory containing isolated execution sandboxes for plugins.
    /// </summary>
    public string SandboxesDirectory { get; set; } = "sandboxes";

    /// <summary>
    /// Maximum execution duration in seconds permitted for an invoked plugin probe.
    /// </summary>
    public int PluginExecutionTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// Default time-to-live for third-party extension component data in seconds.
    /// </summary>
    public int DefaultExtensionTtlSeconds { get; set; } = 3600;

    /// <summary>
    /// Maximum payload byte length accepted by the local extension endpoint.
    /// </summary>
    public int ExtensionPayloadMaxBytes { get; set; } = 1048576; // 1 MB

    /// <summary>
    /// Requires extension API callers to originate strictly from loopback addresses (127.0.0.1 / ::1).
    /// </summary>
    public bool RequireLoopbackForExtensions { get; set; } = false;

    /// <summary>
    /// Capabilities plugins may declare (<c>Heimdall.Contracts.Plugins.PluginCapabilityNames</c>). A plugin that
    /// declares anything else is not installed (or, when the policy is narrowed later, not started). An entry
    /// without scope also allows the scoped forms (<c>fs.read</c> allows <c>fs.read:/data</c>); <c>*</c> allows all -
    /// except for a <b>Lua</b> plugin's file scopes, which need a scoped entry here (<c>fs.read:/var/lib/recipes</c>
    /// covers <c>fs.read:/var/lib/recipes</c> and below): a Lua plugin runs inside the agent with its rights.
    /// <c>plc.write</c> and secrets other than the kiosk token have to be added explicitly. A remote
    /// configuration update cannot widen this list (set it in agent.json on the host).
    /// </summary>
    public List<string> AllowedPluginCapabilities { get; set; } = new()
    {
        "network", "network.loopback", "fs.read", "fs.write", "plc.read", "localapi", "display", "process", "secret:terminal-token"
    };

    /// <summary>
    /// Process plugins are started inside the OS confinement their signed manifest declares
    /// (<c>Confinement.Level</c>: <c>standard</c> by default, <c>strict</c>, or <c>none</c>): a transient systemd
    /// service on Linux (the agent has to run as root), a Job object on Windows. A plugin whose confinement this
    /// host cannot apply is not started, and neither is one that declares <c>none</c> - unless this switch is on.
    /// It is the host's decision, not the plugin's: set it in agent.json; a remote configuration update cannot turn it on.
    /// </summary>
    public bool AllowUnconfinedPlugins { get; set; } = false;

    /// <summary>
    /// Per-plugin settings by plugin id (installed and built-in plugins, e.g. <c>heimdall.kiosk-browser</c>):
    /// whether the plugin is enabled and its configuration values (validated against the plugin's schema).
    /// </summary>
    public Dictionary<string, PluginSettings> Plugins { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>First restart delay of a crashed service plugin in seconds; doubles per consecutive crash.</summary>
    public int PluginRestartBackoffSeconds { get; set; } = 2;

    /// <summary>Upper bound of the restart delay of a crashing service plugin in seconds.</summary>
    public int PluginRestartBackoffMaxSeconds { get; set; } = 300;

    /// <summary>Consecutive crashes after which a service plugin is given up (Failed); 0 = keep retrying at the maximum delay.</summary>
    public int PluginMaxConsecutiveFailures { get; set; } = 0;

    // Resilience
    /// <summary>
    /// Upper bound in bytes for one serialized report published to the backend. A report that is
    /// still larger after its optional inventory lists were trimmed is rejected instead of sent.
    /// </summary>
    public int MaxReportPayloadBytes { get; set; } = 1048576; // 1 MiB

    /// <summary>
    /// Interval in seconds at which the session marker ("last seen alive") is flushed to disk. After a
    /// power loss the next start can only tell when the machine went down to this precision.
    /// </summary>
    public int SessionHeartbeatSeconds { get; set; } = 60;

    // PLC connectivity
    /// <summary>
    /// PLC connections (OPC UA, Modbus TCP, Beckhoff ADS) whose values the agent publishes on
    /// <c>plc_memory</c>. Empty by default: an agent without drivers publishes no PLC values (the ADS
    /// simulation of the dev features is separate). See <see cref="PlcDriverConfig"/>.
    /// </summary>
    public List<PlcDriverConfig> PlcDrivers { get; set; } = new();

    /// <summary>
    /// Properties found in <c>agent.json</c> that this agent version does not know. They are kept and
    /// written back unchanged so saving the configuration never drops settings of a newer version or
    /// of deployment tooling.
    /// </summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalProperties { get; set; }
}

/// <summary>Settings of one plugin in <see cref="AgentConfig.Plugins"/>.</summary>
public class PluginSettings
{
    /// <summary>
    /// Whether the plugin may run. Null = the plugin's default: installed plugins are enabled, built-in
    /// plugins (e.g. the kiosk browser) are disabled until they are switched on.
    /// </summary>
    public bool? Enabled { get; set; }

    /// <summary>Configuration values; missing values take the defaults from the plugin's configuration schema.</summary>
    public JsonObject? Configuration { get; set; }
}

/// <summary>
/// Thread-safe configuration manager providing durable atomic persistence with a last-known-good
/// backup, validation of loaded and updated values, cryptographic signature verification, and
/// environment variable fallbacks.
/// </summary>
public class ConfigurationService : IConfigurationService
{
    private static readonly JsonSerializerOptions MergeReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly ILogger<ConfigurationService> _logger;
    private readonly AgentConfigStore _store;
    private readonly IRecoveryJournal? _recoveryJournal;
    private readonly object _syncLock = new();
    private AgentConfig _config;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConfigurationService"/> class.
    /// </summary>
    /// <param name="logger">Diagnostic logger.</param>
    /// <param name="initialConfig">Optional initial configuration instance; loads from disk if null.</param>
    /// <param name="paths">File layout; resolved for this machine when null.</param>
    /// <param name="recoveryJournal">Receives a notice when the configuration had to be recovered or repaired.</param>
    public ConfigurationService(
        ILogger<ConfigurationService> logger,
        AgentConfig? initialConfig = null,
        AgentPaths? paths = null,
        IRecoveryJournal? recoveryJournal = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _recoveryJournal = recoveryJournal;

        string configPath;
        string? installedConfigPath;
        if (paths != null)
        {
            configPath = paths.ConfigFile;
            installedConfigPath = paths.InstalledConfigFile;
            if (paths.ConfigDirectoryWarning != null) _logger.LogWarning("{Warning}", paths.ConfigDirectoryWarning);
        }
        else
        {
            configPath = Path.Combine(AgentPaths.ResolveConfigDirectory(out var warning, out installedConfigPath), AgentPaths.ConfigFileName);
            if (warning != null) _logger.LogWarning("{Warning}", warning);
        }

        _store = new AgentConfigStore(configPath, installedConfigPath);

        if (initialConfig != null)
        {
            _config = initialConfig;
        }
        else
        {
            LastLoad = _store.Load(Environment.GetEnvironmentVariable("Backend__Url") ?? Environment.GetEnvironmentVariable("BACKEND_URL"));
            _config = LastLoad.Config;
            ReportLoadOutcome(LastLoad);
        }
    }

    /// <summary>
    /// Gets the current active daemon configuration snapshot.
    /// </summary>
    public AgentConfig Config
    {
        get
        {
            lock (_syncLock)
            {
                return _config;
            }
        }
    }

    /// <summary>Full path of <c>agent.json</c>.</summary>
    public string ConfigPath => _store.Path;

    /// <summary>
    /// How the configuration was obtained at start-up (primary file, backup, defaults, first run) and
    /// which values had to be repaired. Null when the configuration was injected.
    /// </summary>
    public ConfigLoadResult? LastLoad { get; }

    private void ReportLoadOutcome(ConfigLoadResult result)
    {
        string defect = RecoveryNotice.DefectName(result.Defect);

        switch (result.Origin)
        {
            case ConfigOrigin.Backup:
                _logger.LogWarning(
                    "Configuration file {Path} was {Defect} ({Detail}); restored the last known good copy from {Backup}. Damaged file kept as {Quarantined}.",
                    _store.Path, defect, result.Detail ?? "no detail", _store.BackupPath, result.QuarantinedCopy ?? "(not kept)");
                _recoveryJournal?.Record(new RecoveryNotice
                {
                    Component = "config",
                    File = _store.Path,
                    Defect = defect,
                    RecoveredFrom = "backup",
                    Severity = "Warning",
                    Detail = $"{result.Detail ?? "no detail"}; restored from {Path.GetFileName(_store.BackupPath)}" +
                             (result.QuarantinedCopy != null ? $"; damaged file kept as {Path.GetFileName(result.QuarantinedCopy)}" : string.Empty)
                });
                break;

            case ConfigOrigin.Defaults:
                _logger.LogCritical(
                    "Configuration file {Path} was {Defect} ({Detail}) and no usable backup exists. Running with safe defaults: " +
                    "server public key, certificates and API keys are gone, signed commands are rejected and the extension API is loopback-only " +
                    "until the configuration is restored. Damaged file kept as {Quarantined}.",
                    _store.Path, defect, result.Detail ?? "no detail", result.QuarantinedCopy ?? "(not kept)");
                _recoveryJournal?.Record(new RecoveryNotice
                {
                    Component = "config",
                    File = _store.Path,
                    Defect = defect,
                    RecoveredFrom = "defaults",
                    Severity = "Critical",
                    Detail = $"{result.Detail ?? "no detail"}; no usable backup, safe defaults active (trust anchors and credentials reset, commands rejected)" +
                             (result.QuarantinedCopy != null ? $"; damaged file kept as {Path.GetFileName(result.QuarantinedCopy)}" : string.Empty)
                });
                break;

            case ConfigOrigin.FirstRun:
                _logger.LogInformation("No configuration found; created {Path} with defaults.", _store.Path);
                break;
        }

        if (result.AdoptedFrom != null)
        {
            _logger.LogWarning("Adopted the configuration installed at {Installed}: the agent now reads and writes {Path}; edit that file from now on.",
                result.AdoptedFrom, _store.Path);
        }

        if (UnsignedCommandsIgnoredBecause(result.Config) is { } ignored)
        {
            _logger.LogWarning("AllowUnsignedCommands is set in {Path} but ignored: {Reason}. Commands need a ServerPublicKey.", _store.Path, ignored);
        }

        foreach (var unknown in result.Issues.Where(i => i.IsUnknownSetting))
        {
            _logger.LogWarning("Unknown configuration setting in {Path}: {Issue}", _store.Path, unknown.ToString());
        }

        var rejected = result.Issues.Where(i => !i.IsUnknownSetting).ToList();
        if (rejected.Count > 0)
        {
            foreach (var issue in rejected)
            {
                _logger.LogWarning("Configuration value rejected: {Issue}", issue.ToString());
            }

            _recoveryJournal?.Record(new RecoveryNotice
            {
                Component = "config",
                File = _store.Path,
                Defect = "invalid",
                RecoveredFrom = "defaults",
                Severity = "Warning",
                Detail = "values outside sane limits: " + string.Join("; ", rejected.Select(i => i.ToString()))
            });
        }
    }

    /// <summary>
    /// Durably and atomically persists the specified configuration to disk and makes it the active
    /// configuration. If it cannot be written the active configuration is left unchanged.
    /// </summary>
    /// <param name="config">The updated configuration instance.</param>
    public void SaveConfig(AgentConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        lock (_syncLock)
        {
            SaveConfigInternal(config);
        }
    }

    private bool SaveConfigInternal(AgentConfig config)
    {
        if (_store.TrySave(config, out var error))
        {
            _config = config;
            return true;
        }

        _logger.LogError("Error saving config to {Path}: {Error}", _store.Path, error);
        return false;
    }

    /// <summary>
    /// Applies a change to a copy of the active configuration, validates the result and, only if it
    /// is acceptable, persists and activates it. The active configuration object is never mutated.
    /// </summary>
    /// <returns>True when the change was validated, persisted and activated.</returns>
    public bool TryUpdate(Action<AgentConfig> change, out IReadOnlyList<ConfigIssue> problems)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (_syncLock)
        {
            AgentConfig candidate;
            try
            {
                candidate = Clone(_config);
                change(candidate);
            }
            catch (Exception ex)
            {
                problems = new[] { new ConfigIssue("(update)", ex.Message, true) };
                return false;
            }

            return TryActivate(candidate, out problems);
        }
    }

    private bool TryActivate(AgentConfig candidate, out IReadOnlyList<ConfigIssue> problems)
    {
        problems = AgentConfigValidator.Validate(candidate).Where(i => i.IsError).ToList();
        if (problems.Count > 0)
        {
            return false;
        }

        if (!SaveConfigInternal(candidate))
        {
            problems = new[] { new ConfigIssue("(persistence)", $"could not write {_store.Path}", true) };
            return false;
        }

        return true;
    }

    private static AgentConfig Clone(AgentConfig config) =>
        JsonSerializer.Deserialize<AgentConfig>(JsonSerializer.Serialize(config)) ?? new AgentConfig();

    /// <summary>Legacy check: RSA-SHA256 signature over the UTF-8 <paramref name="payload"/>.</summary>
    public bool VerifySignature(string payload, string? signatureBase64)
        => VerifyServerSignature(System.Text.Encoding.UTF8.GetBytes(payload ?? string.Empty), signatureBase64);

    /// <inheritdoc />
    public bool VerifyServerSignature(byte[] data, string? signatureBase64)
    {
        if (string.IsNullOrEmpty(_config.ServerPublicKey))
        {
#if HEIMDALL_DEV
            if (CommandHandling.UnsignedCommandsDevBypass.IsActive(_config))
            {
                _logger.LogWarning("SECURITY WARNING: ServerPublicKey is not configured in AgentConfig, but AllowUnsignedCommands is enabled. Insecure dev bypass accepted.");
                return true;
            }
#endif

            _logger.LogError("SECURITY REJECTION: ServerPublicKey is not configured in AgentConfig{Ignored}. Rejecting command (Fail-Secure).",
                UnsignedCommandsIgnoredBecause(_config) is { } why ? $"; AllowUnsignedCommands is ignored: {why}" : " and AllowUnsignedCommands is false");
            return false;
        }

        if (string.IsNullOrEmpty(signatureBase64))
        {
            _logger.LogWarning("Command signature is empty, but ServerPublicKey is configured. Signature verification failed.");
            return false;
        }

        try
        {
            using var rsa = RSA.Create();
            string key = _config.ServerPublicKey.Trim();

            if (key.StartsWith("<", StringComparison.Ordinal))
            {
                rsa.FromXmlString(key);
            }
            else if (key.Contains("-----BEGIN"))
            {
                rsa.ImportFromPem(key);
            }
            else
            {
                try
                {
                    var bytes = Convert.FromBase64String(key);
                    rsa.ImportSubjectPublicKeyInfo(bytes, out _);
                }
                catch (Exception ex) when (ex is FormatException or CryptographicException)
                {
                    // Not Base64 SPKI: legacy XML key without a leading '<' check.
                    rsa.FromXmlString(key);
                }
            }

            var signature = Convert.FromBase64String(signatureBase64);

            bool isValid = rsa.VerifyData(data, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            if (!isValid)
            {
                _logger.LogWarning("Command signature verification failed against configured ServerPublicKey.");
            }
            return isValid;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error verifying RSA command signature.");
            return false;
        }
    }

    public bool UpdateConfigSigned(string jsonConfig, string? signatureBase64)
    {
        if (!VerifySignature(jsonConfig, signatureBase64))
        {
            _logger.LogWarning("Configuration update failed signature verification.");
            return false;
        }

        return ApplyAuthenticatedConfigUpdate(jsonConfig);
    }

    /// <inheritdoc />
    public bool ApplyAuthenticatedConfigUpdate(string jsonConfig) => ApplyAuthenticatedConfigUpdate(jsonConfig, out _);

    /// <inheritdoc />
    public bool ApplyAuthenticatedConfigUpdate(string jsonConfig, out string? problem)
    {
        lock (_syncLock)
        {
            AgentConfig candidate;
            try
            {
                // A remote update may only name settings this agent has: an unknown key used to be stored and
                // acknowledged as applied while it changed nothing (the dashboard's old "sampling interval").
                var unknown = UnknownSettings(jsonConfig);
                if (unknown.Count > 0)
                {
                    problem = $"{string.Join(", ", unknown)} {(unknown.Count == 1 ? "is not a setting" : "are not settings")} of this agent version; nothing was changed";
                    _logger.LogError("Configuration update rejected: {Problem}.", problem);
                    return false;
                }
                candidate = MergeOnto(_config, jsonConfig);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException or ArgumentException)
            {
                problem = $"the payload is not a usable configuration object ({ex.Message})";
                _logger.LogError("Configuration update rejected: payload is not a usable configuration object ({Error}).", ex.Message);
                return false;
            }

            if (WeakensCommandSecurity(_config, candidate) is { } weakened)
            {
                problem = $"a remote update may not change {weakened}; it is set in agent.json on the host";
                _logger.LogError("Configuration update rejected, active configuration unchanged: a remote update may not change {Setting}; set it in agent.json on the host.", weakened);
                return false;
            }

            if (!TryActivate(candidate, out var problems))
            {
                problem = string.Join("; ", problems.Select(p => p.ToString()));
                _logger.LogError("Configuration update rejected, active configuration unchanged: {Problems}", problem);
                return false;
            }
        }

        problem = null;
        _logger.LogInformation("Configuration updated from an authenticated payload.");
        return true;
    }

    /// <summary>Property names of <see cref="AgentConfig"/> a configuration payload may name (any case).</summary>
    private static readonly HashSet<string> SettingNames = typeof(AgentConfig)
        .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
        .Where(p => p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonExtensionDataAttribute), true).Length == 0)
        .Select(p => p.Name)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The top-level keys of a configuration payload that are not settings of <see cref="AgentConfig"/>.</summary>
    internal static List<string> UnknownSettings(string jsonConfig)
    {
        var documentOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        return JsonNode.Parse(jsonConfig, documentOptions: documentOptions) is JsonObject incoming
            ? incoming.Select(p => p.Key).Where(key => !SettingNames.Contains(key)).ToList()
            : new List<string>();
    }

    /// <summary>Why a set <c>AllowUnsignedCommands</c> has no effect in this build and environment, or null.</summary>
    public static string? UnsignedCommandsIgnoredBecause(AgentConfig config)
    {
        if (!config.AllowUnsignedCommands) return null;
#if HEIMDALL_DEV
        return string.Equals(config.Environment, "Production", StringComparison.OrdinalIgnoreCase)
            ? "it is refused in the Production environment"
            : null;
#else
        return "release builds do not contain the unsigned-command bypass";
#endif
    }

    /// <summary>
    /// The setting a remote configuration update (UPDATE_CONFIG / SET_MASTER_POLICY) would weaken, or null.
    /// A signed command must not switch the agent to accepting unsigned or legacy-signed commands or unsigned
    /// plugins, remove its server key or leave Production: after that, anyone holding the shared agent key could
    /// command it. These switches are changed locally (agent.json) only; rotating to another key stays possible.
    /// </summary>
    internal static string? WeakensCommandSecurity(AgentConfig current, AgentConfig candidate)
    {
        if (candidate.AllowUnsignedCommands && !current.AllowUnsignedCommands) return nameof(AgentConfig.AllowUnsignedCommands);
        if (candidate.AllowLegacyCommandSignatures && !current.AllowLegacyCommandSignatures) return nameof(AgentConfig.AllowLegacyCommandSignatures);
        if (candidate.AllowUnsignedPlugins && !current.AllowUnsignedPlugins) return nameof(AgentConfig.AllowUnsignedPlugins);
        if (candidate.AllowUnconfinedPlugins && !current.AllowUnconfinedPlugins) return nameof(AgentConfig.AllowUnconfinedPlugins);
        if ((candidate.AllowedPluginCapabilities ?? new()).Any(c => !(current.AllowedPluginCapabilities ?? new()).Contains(c, StringComparer.OrdinalIgnoreCase)))
            return nameof(AgentConfig.AllowedPluginCapabilities);
        if (string.IsNullOrWhiteSpace(candidate.ServerPublicKey) && !string.IsNullOrWhiteSpace(current.ServerPublicKey)) return nameof(AgentConfig.ServerPublicKey);
        if (!string.Equals(candidate.Environment, current.Environment, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(current.Environment, "Production", StringComparison.OrdinalIgnoreCase)) return nameof(AgentConfig.Environment);
        return null;
    }

    /// <summary>
    /// Overlays the properties present in <paramref name="jsonConfig"/> on the active configuration.
    /// A payload therefore changes exactly what it names: a partial update no longer resets every
    /// omitted setting (backend URL, server public key, API keys) to its default, and property names
    /// are matched case-insensitively. To clear a value it has to be sent explicitly as null.
    /// </summary>
    internal static AgentConfig MergeOnto(AgentConfig current, string jsonConfig)
    {
        var documentOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        if (JsonNode.Parse(jsonConfig, documentOptions: documentOptions) is not JsonObject incoming)
        {
            throw new JsonException("configuration payload must be a JSON object");
        }

        var merged = JsonSerializer.SerializeToNode(current)?.AsObject() ?? new JsonObject();
        foreach (var property in incoming)
        {
            string key = merged.Select(existing => existing.Key)
                .FirstOrDefault(existing => string.Equals(existing, property.Key, StringComparison.OrdinalIgnoreCase)) ?? property.Key;
            merged[key] = property.Value?.DeepClone();
        }

        return merged.Deserialize<AgentConfig>(MergeReadOptions)
               ?? throw new JsonException("configuration payload deserialized to null");
    }
}
