namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging;

/// <summary>Health of a running plugin instance.</summary>
public sealed record PluginHealth(PluginHealthState State, string? Detail = null)
{
    public static readonly PluginHealth Healthy = new(PluginHealthState.Healthy);
    public static PluginHealth Unhealthy(string detail) => new(PluginHealthState.Unhealthy, detail);
}

/// <summary>
/// One running instance of a service plugin. The supervisor calls <see cref="RunAsync"/> once per start:
/// it runs until <paramref name="stoppingToken"/> is cancelled (a clean stop) - returning earlier means
/// the plugin exited, throwing means it crashed; either way the supervisor decides about a restart.
/// </summary>
public interface IPluginRuntime
{
    Task RunAsync(CancellationToken stoppingToken);

    /// <summary>Checked periodically while running; repeated failures count as a hang and restart the plugin.</summary>
    Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Set when the instance runs but its visible part is delegated to another process (e.g. the tray runner
    /// in the interactive session): the status then shows <see cref="PluginRunState.Delegated"/> with this text.
    /// </summary>
    string? DelegatedTo => null;

    /// <summary>Plugin-specific status fields for the status report (no secrets).</summary>
    JsonObject? DescribeStatus() => null;

    /// <summary>
    /// Ends the instance at once: called when a stop did not end <see cref="RunAsync"/> within the stop timeout (a
    /// process plugin kills its process tree and its transient unit). Must not throw. The default does nothing.
    /// </summary>
    void Kill() { }
}

/// <summary>A runtime that accepts named actions (e.g. kiosk browser <c>navigate</c>, <c>reload</c>, <c>screenshot</c>).</summary>
public interface IPluginActionHandler
{
    Task<PluginOperationResult> InvokeAsync(string action, JsonObject? arguments, CancellationToken cancellationToken);
}

/// <summary>
/// A first-party feature packaged as a plugin: compiled into the agent (trusted like the agent itself, no
/// bundle signature), but described by a manifest with kind, capabilities and configuration schema, and
/// enabled, configured, supervised and reported exactly like an installed plugin.
/// </summary>
public interface IBuiltInPlugin
{
    PluginManifest Manifest { get; }

    /// <summary>Whether the plugin runs without <c>Plugins.&lt;id&gt;.Enabled</c> in the configuration.</summary>
    bool EnabledByDefault => false;

    IPluginRuntime CreateRuntime(PluginContext context);

    /// <summary>
    /// What the plugin would refuse in an effective configuration (the schema's defaults applied) beyond what its
    /// configuration schema expresses, e.g. a URL scheme or a combination of settings; empty when it accepts it.
    /// Checked when the configuration is changed (<c>PLUGIN_CONTROL configure</c>, the local API), so such a
    /// configuration is rejected up front instead of being saved and refused at the next start. Quick and free of side
    /// effects.
    /// </summary>
    IReadOnlyList<string> ValidateConfiguration(JsonObject configuration) => Array.Empty<string>();
}

/// <summary>Thrown when a plugin uses something its manifest did not declare (or the policy no longer allows).</summary>
public sealed class PluginCapabilityException : Exception
{
    public PluginCapabilityException(string pluginId, string capability)
        : base($"Plugin '{pluginId}' did not declare (or is not allowed) capability '{capability}'.")
    {
        PluginId = pluginId;
        Capability = capability;
    }

    public string PluginId { get; }
    public string Capability { get; }
}

/// <summary>Named secrets a plugin can request with <c>secret:&lt;name&gt;</c>.</summary>
public interface IPluginSecretProvider
{
    string? GetSecret(string name);
}

/// <summary>
/// Secrets from the agent's environment: <c>terminal-token</c> = <c>HEIMDALL_TERMINAL_TOKEN</c>, in general
/// <c>HEIMDALL_</c> + the name upper-cased with dashes as underscores.
/// </summary>
public sealed class EnvironmentPluginSecretProvider : IPluginSecretProvider
{
    private readonly Func<string, string?> _getEnvironmentVariable;

    public EnvironmentPluginSecretProvider(Func<string, string?>? getEnvironmentVariable = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    public static string VariableFor(string name) => "HEIMDALL_" + name.Trim().ToUpperInvariant().Replace('-', '_').Replace('.', '_');

    public string? GetSecret(string name)
    {
        string? value = _getEnvironmentVariable(VariableFor(name));
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>
/// Secrets of Lua plugins (<c>agent.secret(name)</c>): <c>HEIMDALL_PLUGIN_SECRET_</c> + the name upper-cased with dashes
/// and dots as underscores (<c>api-token</c> = <c>HEIMDALL_PLUGIN_SECRET_API_TOKEN</c>). A Lua plugin runs inside the
/// agent, so it must not share the agent's own namespace (<c>HEIMDALL_AGENT_KEY</c>, <c>HEIMDALL_TERMINAL_TOKEN</c> ...;
/// security review r8 F7). A name with other characters reads nothing.
/// </summary>
public sealed class LuaPluginSecretProvider : IPluginSecretProvider
{
    public const string Prefix = "HEIMDALL_PLUGIN_SECRET_";
    private readonly Func<string, string?> _getEnvironmentVariable;

    public LuaPluginSecretProvider(Func<string, string?>? getEnvironmentVariable = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    /// <summary>The variable of <paramref name="name"/>, or null when the name is empty, longer than 64 characters or has other characters than letters, digits, '-', '_' and '.'.</summary>
    public static string? VariableFor(string name)
    {
        string trimmed = name.Trim();
        if (trimmed.Length is 0 or > 64 || !trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')) return null;
        return Prefix + trimmed.ToUpperInvariant().Replace('-', '_').Replace('.', '_');
    }

    public string? GetSecret(string name)
    {
        if (VariableFor(name) is not { } variable) return null;
        string? value = _getEnvironmentVariable(variable);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}

/// <summary>
/// What a plugin instance gets from the agent. Every privileged accessor checks the plugin's effective
/// capabilities (declared in the manifest and allowed by <c>AllowedPluginCapabilities</c>) first.
/// </summary>
public sealed class PluginContext
{
    private readonly IPluginSecretProvider _secrets;
    private readonly IPluginProcessLauncher _processLauncher;

    public PluginContext(
        PluginManifest manifest,
        IReadOnlyCollection<string> grantedCapabilities,
        JsonObject configuration,
        string dataDirectory,
        ILogger logger,
        IPluginSecretProvider? secrets = null,
        IPluginProcessLauncher? processLauncher = null)
    {
        Manifest = manifest;
        GrantedCapabilities = grantedCapabilities;
        Configuration = configuration;
        DataDirectory = dataDirectory;
        Logger = logger;
        _secrets = secrets ?? new EnvironmentPluginSecretProvider();
        _processLauncher = processLauncher ?? new SystemPluginProcessLauncher(logger);
    }

    public string PluginId => Manifest.PluginId;
    public PluginManifest Manifest { get; }
    public IReadOnlyCollection<string> GrantedCapabilities { get; }
    /// <summary>Effective configuration (schema defaults merged with the configured values; includes secret values).</summary>
    public JsonObject Configuration { get; }
    /// <summary>The plugin's own writable directory (always allowed).</summary>
    public string DataDirectory { get; }
    public ILogger Logger { get; }

    public bool Has(string capability) => PluginCapabilityPolicy.Covers(GrantedCapabilities, capability);

    public void Require(string capability)
    {
        if (!Has(capability)) throw new PluginCapabilityException(PluginId, capability);
    }

    /// <summary>A named secret; requires <c>secret:&lt;name&gt;</c>.</summary>
    public string? GetSecret(string name)
    {
        Require($"{PluginCapabilityNames.Secret}:{name}");
        return _secrets.GetSecret(name);
    }

    /// <summary>The process launcher; requires <c>process</c>.</summary>
    public IPluginProcessLauncher Processes
    {
        get
        {
            Require(PluginCapabilityNames.Process);
            return _processLauncher;
        }
    }

    /// <summary>Whether <paramref name="path"/> may be read (own data directory, or a matching <c>fs.read</c>).</summary>
    public bool MayRead(string path) => IsWithin(path, DataDirectory) || PathAllowed(PluginCapabilityNames.FileSystemRead, path) || PathAllowed(PluginCapabilityNames.FileSystemWrite, path);

    /// <summary>Whether <paramref name="path"/> may be written (own data directory, or a matching <c>fs.write</c>).</summary>
    public bool MayWrite(string path) => IsWithin(path, DataDirectory) || PathAllowed(PluginCapabilityNames.FileSystemWrite, path);

    private bool PathAllowed(string capabilityName, string path) =>
        GrantedCapabilities.Select(PluginCapabilityNames.Parse).Any(c =>
            c.Name == capabilityName && (string.IsNullOrEmpty(c.Scope) || IsWithin(path, c.Scope)));

    private static bool IsWithin(string path, string root)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return full.Equals(fullRoot, comparison) || full.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    public string? GetString(string key) =>
        Configuration[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    public int GetInt(string key, int fallback) =>
        PluginManifestRules.TryGetNumber(Configuration[key], out double d) ? (int)d : fallback;

    public bool GetBool(string key, bool fallback) =>
        Configuration[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    public IReadOnlyList<string> GetStrings(string key) =>
        Configuration[key] is JsonArray a ? a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList() : Array.Empty<string>();

    internal static PluginOperationResult Denied(string pluginId, string message) =>
        new(false, message, ErrorCode: ErrorCode.PluginExecutionDenied);
}
