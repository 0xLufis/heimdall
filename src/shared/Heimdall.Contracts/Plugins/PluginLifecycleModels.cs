namespace Heimdall.Contracts.Plugins;

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>Plugin kinds (<see cref="PluginManifest.Kind"/>).</summary>
public static class PluginKinds
{
    /// <summary>One-shot: started by EXECUTE_PLUGIN, runs to completion within the execution timeout.</summary>
    public const string Command = "Command";

    /// <summary>Long-running: started, supervised (health, restart with back-off) and stopped by the agent.</summary>
    public const string Service = "Service";

    public static string Normalize(string? kind) =>
        string.Equals(kind, Service, StringComparison.OrdinalIgnoreCase) ? Service
        : string.IsNullOrWhiteSpace(kind) || string.Equals(kind, Command, StringComparison.OrdinalIgnoreCase) ? Command
        : kind.Trim();
}

/// <summary>
/// Capability names a manifest can declare (<see cref="PluginManifest.Capabilities"/>). Scoped capabilities
/// carry their scope after a colon: <c>fs.read:/var/lib/recipes</c>, <c>secret:terminal-token</c>.
/// </summary>
public static class PluginCapabilityNames
{
    /// <summary>Outbound network access beyond the local host.</summary>
    public const string Network = "network";
    /// <summary>Network access to the local host only (loopback services, the browser DevTools port).</summary>
    public const string NetworkLoopback = "network.loopback";
    /// <summary>Read files below the given path (<c>fs.read:&lt;path&gt;</c>; unscoped = anywhere).</summary>
    public const string FileSystemRead = "fs.read";
    /// <summary>Write files below the given path (<c>fs.write:&lt;path&gt;</c>); the plugin's own data directory is always writable.</summary>
    public const string FileSystemWrite = "fs.write";
    /// <summary>Read PLC values through the agent's drivers.</summary>
    public const string PlcRead = "plc.read";
    /// <summary>Write PLC values through the agent's drivers (never allowed by the default policy).</summary>
    public const string PlcWrite = "plc.write";
    /// <summary>Use the agent's local extension API (components, telemetry, events); the plugin receives its key.</summary>
    public const string LocalApi = "localapi";
    /// <summary>Show windows / UI on the interactive desktop.</summary>
    public const string Display = "display";
    /// <summary>Start further processes (e.g. a browser).</summary>
    public const string Process = "process";
    /// <summary>Read a named agent secret (<c>secret:&lt;name&gt;</c>, scope required).</summary>
    public const string Secret = "secret";

    public static readonly IReadOnlyList<string> All = new[]
    {
        Network, NetworkLoopback, FileSystemRead, FileSystemWrite, PlcRead, PlcWrite, LocalApi, Display, Process, Secret
    };

    /// <summary>
    /// Capabilities a schema-1 manifest (no declared capabilities) is treated as having: what an unrestricted
    /// child process of the agent could always do. The local API key, PLC access and secrets are not part of it.
    /// </summary>
    public static readonly IReadOnlyList<string> LegacyDefaults = new[] { Network, FileSystemRead, FileSystemWrite, Process };

    /// <summary>Splits <c>name:scope</c>; the name is lower-cased, the scope kept as written.</summary>
    public static (string Name, string? Scope) Parse(string capability)
    {
        string trimmed = capability.Trim();
        int colon = trimmed.IndexOf(':');
        return colon < 0
            ? (trimmed.ToLowerInvariant(), null)
            : (trimmed[..colon].Trim().ToLowerInvariant(), trimmed[(colon + 1)..].Trim());
    }
}

/// <summary>A plugin this plugin requires (<see cref="PluginManifest.Dependencies"/>).</summary>
public record PluginDependency
{
    public string PluginId { get; init; } = string.Empty;
    /// <summary>Lowest acceptable version; null = any.</summary>
    public string? MinVersion { get; init; }
}

/// <summary>Minimal JSON-schema-like description of a plugin's configuration object.</summary>
public record PluginConfigurationSchema
{
    public Dictionary<string, PluginConfigurationProperty> Properties { get; init; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Required { get; init; } = new();
}

/// <summary>One configuration property: type <c>string</c>, <c>integer</c>, <c>number</c>, <c>boolean</c> or <c>array</c> (of strings).</summary>
public record PluginConfigurationProperty
{
    public string Type { get; init; } = "string";
    public string? Description { get; init; }
    public JsonElement? Default { get; init; }
    /// <summary>Allowed values (strings, compared case-insensitively).</summary>
    public List<string>? Enum { get; init; }
    public double? Minimum { get; init; }
    public double? Maximum { get; init; }
    /// <summary>Secret values are never returned by the APIs, logged or reported (shown as <c>***</c>).</summary>
    public bool Secret { get; init; }
}

/// <summary>Supervision of a service plugin (all optional; the agent's defaults apply).</summary>
public record PluginServiceOptions
{
    /// <summary><c>Always</c>, <c>OnFailure</c> (default: a clean exit is final) or <c>Never</c>.</summary>
    public string RestartPolicy { get; init; } = PluginRestartPolicies.OnFailure;
    /// <summary>Start automatically when installed / enabled (default true).</summary>
    public bool AutoStart { get; init; } = true;
    /// <summary>Seconds between health checks (0 = agent default).</summary>
    public int HealthCheckIntervalSeconds { get; init; }
    /// <summary>Consecutive failed health checks after which the plugin counts as hung and is restarted (0 = agent default).</summary>
    public int UnhealthyThreshold { get; init; }
}

public static class PluginRestartPolicies
{
    public const string Always = "Always";
    public const string OnFailure = "OnFailure";
    public const string Never = "Never";
}

/// <summary>Lifecycle state of an installed or built-in plugin as reported by the agent.</summary>
public enum PluginRunState
{
    /// <summary>Installed command plugin (runs on EXECUTE_PLUGIN), or a service that is not started.</summary>
    Installed,
    /// <summary>Turned off in the agent configuration (<c>Plugins.&lt;id&gt;.Enabled = false</c>).</summary>
    Disabled,
    Starting,
    Running,
    /// <summary>Exited or crashed; waiting for the back-off delay before the next start.</summary>
    BackingOff,
    Stopping,
    /// <summary>Stopped on request (or exited cleanly with restart policy OnFailure / Never).</summary>
    Stopped,
    /// <summary>The visible part runs in another process (e.g. the tray runner in the interactive session).</summary>
    Delegated,
    /// <summary>Not runnable: incompatible, capability denied, invalid configuration or crash loop limit reached.</summary>
    Failed
}

public enum PluginHealthState
{
    Unknown,
    Healthy,
    Unhealthy
}

/// <summary>Structured plugin status: local API, inventory report (component <c>plugin:&lt;id&gt;</c>) and command results.</summary>
public record PluginStatusReport
{
    public string PluginId { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    /// <summary>Version kept for rollback (null when there is none).</summary>
    public string? PreviousVersion { get; init; }
    public string Kind { get; init; } = PluginKinds.Command;
    /// <summary>
    /// How the agent runs it (<see cref="PluginRuntimes"/>): <c>process</c>, <c>lua</c> (details in
    /// <see cref="Extra"/><c>.lua</c>: last error, last tick, budget overruns) or <c>builtin</c>.
    /// </summary>
    public string Runtime { get; init; } = PluginRuntimes.Process;
    public bool IsBuiltIn { get; init; }
    public bool IsSigned { get; init; }
    public bool IsSandboxed { get; init; }
    public bool Enabled { get; init; } = true;
    public PluginRunState State { get; init; }
    public PluginHealthState Health { get; init; }
    public string? HealthDetail { get; init; }
    /// <summary>Why the plugin is failed / backing off / delegated (never contains secrets).</summary>
    public string? Detail { get; init; }
    public int Restarts { get; init; }
    public int ConsecutiveFailures { get; init; }
    public int? LastExitCode { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? StartedUtc { get; init; }
    public DateTimeOffset? NextRestartUtc { get; init; }
    public DateTimeOffset? InstalledUtc { get; init; }
    public List<string> Capabilities { get; init; } = new();
    /// <summary>Plugin-specific status (e.g. the kiosk browser's mode, browser and redacted URL).</summary>
    public JsonObject? Extra { get; init; }
}

/// <summary>
/// Payload of the signed <c>PLUGIN_CONTROL</c> command: <c>start</c>, <c>stop</c>, <c>restart</c>,
/// <c>rollback</c>, <c>configure</c> (<see cref="Enabled"/> and / or <see cref="Configuration"/>) or
/// <c>action</c> (<see cref="ActionName"/> with <see cref="Arguments"/>, e.g. the kiosk browser's
/// <c>navigate</c> / <c>reload</c>).
/// </summary>
public record PluginControlRequest
{
    public string PluginId { get; init; } = string.Empty;
    public string Operation { get; init; } = string.Empty;
    public bool? Enabled { get; init; }
    public JsonObject? Configuration { get; init; }
    public string? ActionName { get; init; }
    public JsonObject? Arguments { get; init; }
}

public static class PluginControlOperations
{
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Restart = "restart";
    public const string Rollback = "rollback";
    public const string Configure = "configure";
    public const string Action = "action";
}

/// <summary>Result of a lifecycle operation on a plugin.</summary>
public record PluginOperationResult(bool Success, string Message, PluginStatusReport? Status = null, Heimdall.Contracts.Errors.ErrorCode ErrorCode = Heimdall.Contracts.Errors.ErrorCode.None)
{
    /// <summary>Optional binary payload of an action (e.g. a PNG screenshot); not serialized into command results.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public byte[]? Content { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ContentType { get; init; }
    public JsonObject? Data { get; init; }
}
