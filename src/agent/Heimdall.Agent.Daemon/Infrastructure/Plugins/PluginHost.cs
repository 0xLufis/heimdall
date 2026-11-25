namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Runs and controls service plugins; reports the status of every plugin.</summary>
public interface IPluginHost
{
    Task<PluginOperationResult> StartAsync(string pluginId);
    Task<PluginOperationResult> StopAsync(string pluginId);
    Task<PluginOperationResult> RestartAsync(string pluginId);
    /// <summary>Invokes a named action on the running instance (e.g. the kiosk browser's <c>reload</c>).</summary>
    Task<PluginOperationResult> InvokeActionAsync(string pluginId, string action, JsonObject? arguments, CancellationToken cancellationToken = default);
    /// <summary>The running instance of a service plugin, or null.</summary>
    IPluginRuntime? GetRuntime(string pluginId);
    PluginStatusReport? GetStatus(string pluginId);
    IReadOnlyList<PluginStatusReport> GetStatuses();
    /// <summary>Brings running service plugins in line with the catalogue and configuration.</summary>
    Task ReconcileAsync(CancellationToken cancellationToken = default);
    /// <summary>Stops every service plugin (agent shutdown).</summary>
    Task StopAllAsync();
}

/// <summary>
/// Hosts service plugins (installed bundles and built-ins). A reconcile pass - at start, after every catalogue
/// or settings change and every <see cref="ReconcileInterval"/> - starts enabled, runnable service plugins
/// (unless stopped by an operator), restarts one whose version, configuration or granted capabilities
/// changed, and stops one that was disabled, uninstalled or lost a capability. Each runs under a
/// <see cref="SupervisedPlugin"/> (restart with back-off, hang detection). All are stopped on agent shutdown.
/// </summary>
public sealed class PluginHost : BackgroundService, IPluginHost
{
    public static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(10);

    private readonly IPluginManager _manager;
    private readonly IConfigurationService _configService;
    private readonly IPluginSandboxService _sandbox;
    private readonly ILogger<PluginHost> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IPluginProcessLauncher _launcher;
    private readonly IPluginSecretProvider _secrets;
    private readonly string _dataRoot;
    private readonly TimeProvider _time;
    private readonly Func<PluginSupervisorOptions, PluginSupervisorOptions>? _tuneOptions;
    private readonly Heimdall.Agent.Daemon.Extensions.IExtensionApiKey? _extensionKey;
    private readonly Lua.ILuaPluginEngine? _luaEngine;
    private readonly SemaphoreSlim _reconcileLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _operatorStopped = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="StartAfterStop">The plugin was running when a change arrived that it has not ended for yet.</param>
    private sealed record Entry(SupervisedPlugin Supervisor, string Fingerprint, bool StartAfterStop = false);

    public PluginHost(
        IPluginManager manager,
        IConfigurationService configService,
        IPluginSandboxService sandbox,
        ILogger<PluginHost> logger,
        ILoggerFactory loggerFactory,
        IPluginProcessLauncher? launcher = null,
        IPluginSecretProvider? secrets = null,
        string? dataRoot = null,
        TimeProvider? time = null,
        Func<PluginSupervisorOptions, PluginSupervisorOptions>? tuneOptions = null,
        Heimdall.Agent.Daemon.Extensions.IExtensionApiKey? extensionKey = null,
        Lua.ILuaPluginEngine? luaEngine = null)
    {
        _luaEngine = luaEngine;
        _manager = manager;
        _configService = configService;
        _sandbox = sandbox;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _launcher = launcher ?? new SystemPluginProcessLauncher(logger);
        _secrets = secrets ?? new EnvironmentPluginSecretProvider();
        _dataRoot = dataRoot ?? Path.Combine(AppContext.BaseDirectory, "plugin-data");
        _time = time ?? TimeProvider.System;
        _tuneOptions = tuneOptions;
        _extensionKey = extensionKey;
        _manager.PluginsChanged += (_, _) => _wake.Release();
    }

    /// <summary>The plugin's own writable directory, <c>&lt;data root&gt;/&lt;id&gt;/data</c> (throws for anything that is not a plugin id).</summary>
    public string DataDirectoryFor(string pluginId) => PluginDirectories.DataDirectory(_dataRoot, pluginId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ReconcileAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Plugin reconcile pass failed.");
            }

            try
            {
                await _wake.WaitAsync(ReconcileInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        await StopAllAsync().ConfigureAwait(false);
    }

    public async Task StopAllAsync()
    {
        List<SupervisedPlugin> supervisors;
        lock (_gate) supervisors = _entries.Values.Select(e => e.Supervisor).ToList();
        await Task.WhenAll(supervisors.Select(s => s.StopAsync("Agent stopping."))).ConfigureAwait(false);
        if (supervisors.Count > 0) _logger.LogInformation("Stopped {Count} service plugin(s).", supervisors.Count);
    }

    public async Task ReconcileAsync(CancellationToken cancellationToken = default)
    {
        await _reconcileLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ReconcileLockedAsync().ConfigureAwait(false);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    /// <summary>
    /// The reconcile pass; the caller holds <see cref="_reconcileLock"/>. The operator commands (start, stop, restart) hold
    /// it too: one that took an entry while a pass replaced it (a changed configuration) acted on the old supervisor and
    /// could leave it running next to the new one, or start the new one after an operator stop.
    /// </summary>
    private async Task ReconcileLockedAsync()
    {
        var catalog = _manager.GetCatalog().Where(d => d.Manifest.Kind == PluginKinds.Service).ToList();
        var ids = new HashSet<string>(catalog.Select(d => d.Manifest.PluginId), StringComparer.OrdinalIgnoreCase);

        // Uninstalled
        List<(string Id, Entry Entry)> gone;
        lock (_gate) gone = _entries.Where(e => !ids.Contains(e.Key)).Select(e => (e.Key, e.Value)).ToList();
        foreach (var (id, entry) in gone)
        {
            await entry.Supervisor.StopAsync("Uninstalled.").ConfigureAwait(false);
            // An instance that has not ended stays tracked and is stopped again on the next pass.
            if (!entry.Supervisor.IsActive)
            {
                lock (_gate) _entries.Remove(id);
                await entry.Supervisor.DisposeAsync().ConfigureAwait(false);
            }
        }

        foreach (var descriptor in catalog)
        {
            string id = descriptor.Manifest.PluginId;
            Entry? entry;
            bool operatorStopped;
            lock (_gate)
            {
                _entries.TryGetValue(id, out entry);
                operatorStopped = _operatorStopped.Contains(id);
            }

            string? blocked = _manager.GetBlockingReason(descriptor);
            if (blocked != null)
            {
                if (entry != null)
                {
                    if (entry.Supervisor.IsActive)
                    {
                        _logger.LogWarning("Stopping plugin '{PluginId}': {Reason}", id, blocked);
                        await entry.Supervisor.StopAsync(blocked).ConfigureAwait(false);
                    }
                    // Forget it (review plugins-01): when the block is lifted (enabled again, capability allowed
                    // again ...) nothing else would differ, so the pass that finds it unblocked creates and starts
                    // it like a new plugin. Its status meanwhile says Disabled / Failed with the reason.
                    if (!entry.Supervisor.IsActive)
                    {
                        lock (_gate)
                        {
                            if (_entries.TryGetValue(id, out var current) && ReferenceEquals(current, entry)) _entries.Remove(id);
                        }
                        await entry.Supervisor.DisposeAsync().ConfigureAwait(false);
                    }
                }
                continue;
            }

            string fingerprint = Fingerprint(descriptor);
            if (entry != null && entry.Fingerprint != fingerprint)
            {
                bool wasActive = entry.Supervisor.IsActive || entry.StartAfterStop;
                // A run that failed (the runtime could not be created, a crash loop that was given up) is tried
                // again with the changed version or configuration, which may well be the fix.
                bool hadFailed = entry.Supervisor.Snapshot.State == PluginRunState.Failed;
                _logger.LogInformation("Plugin '{PluginId}' changed (version, configuration or capabilities); {Action}.", id, wasActive || hadFailed ? "restarting it" : "re-creating it");
                await entry.Supervisor.StopAsync("Replaced by a changed version or configuration.").ConfigureAwait(false);
                if (entry.Supervisor.IsActive)
                {
                    // Review main-24: never a second instance next to one that has not ended (same data directory,
                    // ports, browser profile). The changed plugin starts on a later pass, once it has.
                    _logger.LogWarning("Plugin '{PluginId}' has not ended yet; its changed version or configuration starts once it has.", id);
                    var waiting = entry with { StartAfterStop = wasActive };
                    lock (_gate)
                    {
                        if (_entries.TryGetValue(id, out var current) && ReferenceEquals(current, entry)) _entries[id] = waiting;
                    }
                    continue;
                }
                await entry.Supervisor.DisposeAsync().ConfigureAwait(false);
                entry = await CreateEntryAsync(descriptor, fingerprint).ConfigureAwait(false);
                bool autoStart = descriptor.Manifest.Service?.AutoStart ?? true;
                if ((wasActive || (hadFailed && autoStart)) && !operatorStopped) entry.Supervisor.Start();
                continue;
            }

            if (entry == null)
            {
                entry = await CreateEntryAsync(descriptor, fingerprint).ConfigureAwait(false);
                bool autoStart = descriptor.Manifest.Service?.AutoStart ?? true;
                if (autoStart && !operatorStopped)
                {
                    _logger.LogInformation("Starting service plugin '{PluginId}' v{Version}.", id, descriptor.Manifest.Version);
                    entry.Supervisor.Start();
                }
            }
        }
    }

    /// <summary>A supervisor for the plugin, owned by its entry: disposed when the entry is dropped (uninstalled, blocked, replaced).</summary>
    private async Task<Entry> CreateEntryAsync(PluginDescriptor descriptor, string fingerprint)
    {
        string id = descriptor.Manifest.PluginId;
        var options = SupervisorOptionsFor(descriptor);
        var logger = _loggerFactory.CreateLogger($"Plugin.{id}");
        SupervisedPlugin? supervisor = new SupervisedPlugin(id, () => CreateRuntime(id), options, logger, _time);
        try
        {
            var entry = new Entry(supervisor, fingerprint);
            lock (_gate) _entries[id] = entry;
            supervisor = null;   // the entry owns it now
            return entry;
        }
        finally
        {
            if (supervisor != null) await supervisor.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Called by the supervisor for every start: always uses the current catalogue entry and settings.</summary>
    private IPluginRuntime CreateRuntime(string pluginId)
    {
        var descriptor = _manager.Find(pluginId) ?? throw new InvalidOperationException($"Plugin '{pluginId}' is no longer installed.");
        if (_manager.GetBlockingReason(descriptor) is { } blocked) throw new InvalidOperationException(blocked);
        var context = CreateContext(descriptor);
        if (descriptor.BuiltIn != null) return descriptor.BuiltIn.CreateRuntime(context);
        if (PluginRuntimes.IsLua(descriptor.Manifest))
            return (_luaEngine ?? throw new InvalidOperationException("This agent has no Lua plugin runtime.")).CreateServiceRuntime(descriptor.Bundle!, context);

        var config = _configService.Config;
        // The key the extension API requires of every caller (generated on the first start when none is configured).
        string? extensionKey = _extensionKey?.Current(config)
            ?? (string.IsNullOrEmpty(config.ExtensionApiKey) ? Environment.GetEnvironmentVariable("HEIMDALL_EXTENSION_KEY") : config.ExtensionApiKey);
        string agentUrl = LocalApi.LocalApiBinding.ResolveUrls(Environment.GetEnvironmentVariable).Split(';', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "http://localhost:5998";
        return new ProcessPluginRuntime(descriptor.Bundle!, _sandbox, context, _launcher, agentUrl, extensionKey);
    }

    public PluginContext CreateContext(PluginDescriptor descriptor)
    {
        var problems = new List<string>();
        var configuration = _manager.ResolveConfiguration(descriptor, problems);
        if (problems.Count > 0) throw new InvalidOperationException("Invalid configuration: " + string.Join(" ", problems));
        var granted = PluginManifestRules.EffectiveCapabilities(descriptor.Manifest)
            .Where(c => PluginCapabilityPolicy.Covers(_configService.Config.AllowedPluginCapabilities ?? new List<string>(), c))
            .ToList();
        string id = descriptor.Manifest.PluginId;
        return new PluginContext(descriptor.Manifest, granted, configuration, DataDirectoryFor(id),
            _loggerFactory.CreateLogger($"Plugin.{id}"), _secrets, _launcher);
    }

    private PluginSupervisorOptions SupervisorOptionsFor(PluginDescriptor descriptor)
    {
        var config = _configService.Config;
        var service = descriptor.Manifest.Service;
        var options = new PluginSupervisorOptions
        {
            BackoffBase = TimeSpan.FromSeconds(Math.Max(1, config.PluginRestartBackoffSeconds)),
            BackoffMax = TimeSpan.FromSeconds(Math.Max(config.PluginRestartBackoffSeconds, config.PluginRestartBackoffMaxSeconds)),
            MaxConsecutiveFailures = config.PluginMaxConsecutiveFailures,
            RestartPolicy = service?.RestartPolicy ?? PluginRestartPolicies.OnFailure,
            HealthCheckInterval = service is { HealthCheckIntervalSeconds: > 0 }
                ? TimeSpan.FromSeconds(Math.Min(service.HealthCheckIntervalSeconds, PluginManifestRules.MaxHealthCheckIntervalSeconds))
                : TimeSpan.FromSeconds(30),
            UnhealthyThreshold = service is { UnhealthyThreshold: > 0 } ? Math.Min(service.UnhealthyThreshold, PluginManifestRules.MaxUnhealthyThreshold) : 3
        };
        return _tuneOptions?.Invoke(options) ?? options;
    }

    private string Fingerprint(PluginDescriptor descriptor)
    {
        var problems = new List<string>();
        var configuration = _manager.ResolveConfiguration(descriptor, problems);
        var granted = PluginManifestRules.EffectiveCapabilities(descriptor.Manifest)
            .Where(c => PluginCapabilityPolicy.Covers(_configService.Config.AllowedPluginCapabilities ?? new List<string>(), c));
        return $"{descriptor.Manifest.Version}|{descriptor.Bundle?.Manifest.PayloadHash}|{configuration.ToJsonString()}|{string.Join(",", granted)}";
    }

    // ---------------------------------------------------------------- control

    public async Task<PluginOperationResult> StartAsync(string pluginId)
    {
        var descriptor = _manager.Find(pluginId);
        if (descriptor == null) return NotFound(pluginId);
        string id = descriptor.Manifest.PluginId;
        if (descriptor.Manifest.Kind != PluginKinds.Service)
            return new PluginOperationResult(false, $"Plugin '{id}' is a command plugin; run it with EXECUTE_PLUGIN.", ErrorCode: ErrorCode.InvalidInput);
        if (_manager.GetBlockingReason(descriptor) is { } blocked)
            return new PluginOperationResult(false, $"Plugin '{id}' cannot start: {blocked}", GetStatus(id), ErrorCode.PluginExecutionDenied);

        await _reconcileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            return await StartLockedAsync(id).ConfigureAwait(false);
        }
        finally
        {
            _reconcileLock.Release();
        }
    }

    /// <summary>Starts the plugin's current supervisor; the caller holds <see cref="_reconcileLock"/>.</summary>
    private async Task<PluginOperationResult> StartLockedAsync(string id)
    {
        lock (_gate) _operatorStopped.Remove(id);
        await ReconcileLockedAsync().ConfigureAwait(false);
        Entry? entry;
        lock (_gate) _entries.TryGetValue(id, out entry);
        if (entry == null) return new PluginOperationResult(false, $"Plugin '{id}' could not be prepared.", GetStatus(id), ErrorCode.InternalError);
        entry.Supervisor.Start();
        _logger.LogInformation("Plugin '{PluginId}' started on request.", id);
        return new PluginOperationResult(true, $"Plugin '{id}' started.", GetStatus(id));
    }

    public async Task<PluginOperationResult> StopAsync(string pluginId)
    {
        var descriptor = _manager.Find(pluginId);
        if (descriptor == null) return NotFound(pluginId);
        string id = descriptor.Manifest.PluginId;
        await _reconcileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Entry? entry;
            lock (_gate)
            {
                _operatorStopped.Add(id);
                _entries.TryGetValue(id, out entry);
            }
            if (entry != null)
            {
                await entry.Supervisor.StopAsync("Stopped on request.").ConfigureAwait(false);
                if (entry.Supervisor.IsActive)
                    return new PluginOperationResult(false, $"Plugin '{id}' did not end when it was stopped and killed; it is still stopping.", GetStatus(id), ErrorCode.InternalError);
            }
        }
        finally
        {
            _reconcileLock.Release();
        }
        _logger.LogInformation("Plugin '{PluginId}' stopped on request.", id);
        return new PluginOperationResult(true, $"Plugin '{id}' stopped.", GetStatus(id));
    }

    public async Task<PluginOperationResult> RestartAsync(string pluginId)
    {
        var descriptor = _manager.Find(pluginId);
        if (descriptor == null) return NotFound(pluginId);
        string id = descriptor.Manifest.PluginId;
        if (descriptor.Manifest.Kind != PluginKinds.Service)
            return new PluginOperationResult(false, $"Plugin '{id}' is a command plugin; run it with EXECUTE_PLUGIN.", ErrorCode: ErrorCode.InvalidInput);
        if (_manager.GetBlockingReason(descriptor) is { } blocked)
            return new PluginOperationResult(false, $"Plugin '{id}' cannot start: {blocked}", GetStatus(id), ErrorCode.PluginExecutionDenied);
        await _reconcileLock.WaitAsync().ConfigureAwait(false);
        try
        {
            Entry? entry;
            lock (_gate) _entries.TryGetValue(id, out entry);
            if (entry == null) return await StartLockedAsync(id).ConfigureAwait(false);
            lock (_gate) _operatorStopped.Remove(id);
            if (!await entry.Supervisor.RestartAsync().ConfigureAwait(false))
                return new PluginOperationResult(false, $"Plugin '{id}' did not end when it was stopped and killed; it was not started again.", GetStatus(id), ErrorCode.InternalError);
        }
        finally
        {
            _reconcileLock.Release();
        }
        _logger.LogInformation("Plugin '{PluginId}' restarted on request.", id);
        return new PluginOperationResult(true, $"Plugin '{id}' restarted.", GetStatus(id));
    }

    public async Task<PluginOperationResult> InvokeActionAsync(string pluginId, string action, JsonObject? arguments, CancellationToken cancellationToken = default)
    {
        var descriptor = _manager.Find(pluginId);
        if (descriptor == null) return NotFound(pluginId);
        if (GetRuntime(descriptor.Manifest.PluginId) is not IPluginActionHandler handler)
            return new PluginOperationResult(false, $"Plugin '{descriptor.Manifest.PluginId}' is not running or has no actions.", GetStatus(descriptor.Manifest.PluginId), ErrorCode.InvalidInput);
        try
        {
            return await handler.InvokeAsync(action, arguments, cancellationToken).ConfigureAwait(false);
        }
        catch (PluginCapabilityException ex)
        {
            return new PluginOperationResult(false, ex.Message, ErrorCode: ErrorCode.PluginExecutionDenied);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Action '{Action}' of plugin '{PluginId}' failed.", action, descriptor.Manifest.PluginId);
            return new PluginOperationResult(false, $"Action '{action}' failed: {ex.Message}", ErrorCode: ErrorCode.InternalError);
        }
    }

    public IPluginRuntime? GetRuntime(string pluginId)
    {
        if (PluginIds.Canonicalize(pluginId) is not { } id) return null;
        lock (_gate) return _entries.TryGetValue(id, out var entry) ? entry.Supervisor.CurrentRuntime : null;
    }

    private static PluginOperationResult NotFound(string pluginId) =>
        PluginIds.Canonicalize(pluginId) is { } id
            ? new(false, $"Plugin '{id}' is not installed.", ErrorCode: ErrorCode.PluginNotFound)
            : new(false, PluginIds.Problem(pluginId?.Trim().ToLowerInvariant()) ?? "Not a plugin id.", ErrorCode: ErrorCode.InvalidInput);

    // ---------------------------------------------------------------- status

    public IReadOnlyList<PluginStatusReport> GetStatuses() => _manager.GetCatalog().Select(BuildStatus).ToList();

    public PluginStatusReport? GetStatus(string pluginId) => _manager.Find(pluginId) is { } d ? BuildStatus(d) : null;

    private PluginStatusReport BuildStatus(PluginDescriptor descriptor)
    {
        string id = descriptor.Manifest.PluginId;
        bool enabled = _manager.IsEnabled(descriptor);
        string? blocked = _manager.GetBlockingReason(descriptor);
        Entry? entry;
        bool operatorStopped;
        lock (_gate)
        {
            _entries.TryGetValue(id, out entry);
            operatorStopped = _operatorStopped.Contains(id);
        }

        var report = new PluginStatusReport
        {
            PluginId = id,
            Name = descriptor.Manifest.Name,
            Version = descriptor.Manifest.Version,
            PreviousVersion = descriptor.PreviousVersion,
            Kind = descriptor.Manifest.Kind ?? PluginKinds.Command,
            Runtime = descriptor.IsBuiltIn ? PluginRuntimes.BuiltIn : PluginRuntimes.Of(descriptor.Manifest),
            IsBuiltIn = descriptor.IsBuiltIn,
            IsSigned = descriptor.IsSigned,
            IsSandboxed = descriptor.IsSandboxed,
            Enabled = enabled,
            InstalledUtc = descriptor.InstalledUtc,
            Capabilities = PluginManifestRules.EffectiveCapabilities(descriptor.Manifest).ToList(),
            State = PluginRunState.Installed
        };

        var snapshot = entry?.Supervisor.Snapshot;
        if (snapshot != null)
        {
            report = report with
            {
                State = snapshot.State,
                Health = snapshot.Health,
                HealthDetail = snapshot.HealthDetail,
                Detail = snapshot.Detail,
                Restarts = snapshot.Restarts,
                ConsecutiveFailures = snapshot.ConsecutiveFailures,
                LastExitCode = snapshot.LastExitCode,
                LastError = snapshot.LastError,
                StartedUtc = snapshot.StartedUtc,
                NextRestartUtc = snapshot.NextRestartUtc,
                Extra = snapshot.Extra
            };
        }

        // A command plugin has no supervisor: its status says what confinement each execution gets (review ui-11: the
        // dashboard read the missing field as "not a separate process").
        if (report.Extra == null && descriptor.BuiltIn == null && PluginRuntimes.IsLua(descriptor.Manifest))
        {
            // A Lua plugin between runs (a command plugin, a service that is not running): its counters and sandbox.
            report = report with { Extra = _luaEngine?.DescribeStatus(descriptor.Manifest) ?? new JsonObject { ["runtime"] = PluginRuntimes.Lua } };
        }
        else if (report.Extra == null && descriptor.BuiltIn == null && PluginKinds.Normalize(descriptor.Manifest.Kind) == PluginKinds.Command)
        {
            try
            {
                report = report with { Extra = new JsonObject { ["confinement"] = _sandbox.PlanConfinement(descriptor.Manifest).ToJson() } };
            }
            catch (ArgumentException)
            {
                // Not a plugin id: such a plugin is not loaded in the first place.
            }
        }

        bool running = snapshot is { State: PluginRunState.Running or PluginRunState.Starting or PluginRunState.BackingOff or PluginRunState.Delegated or PluginRunState.Stopping };
        if (!enabled && !running) report = report with { State = PluginRunState.Disabled, Detail = blocked };
        else if (blocked != null && !running) report = report with { State = PluginRunState.Failed, Detail = blocked };
        else if (operatorStopped && !running) report = report with { State = PluginRunState.Stopped, Detail = "Stopped on request." };
        return report;
    }
}
