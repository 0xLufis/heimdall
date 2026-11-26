namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Heimdall.Lua.Sandbox;
using Microsoft.Extensions.Logging;
using MoonSharp.Interpreter;

/// <summary>Runs Lua plugins (<see cref="PluginRuntimes.Lua"/>): command runs and service runtimes.</summary>
public interface ILuaPluginEngine
{
    /// <summary>
    /// One run of a Lua command plugin (EXECUTE_PLUGIN): loads the entrypoint, calls <c>main(args)</c> when the script
    /// defines it, and answers its print output plus the JSON of the return value. One run per plugin at a time.
    /// </summary>
    Task<PluginExecutionResult> ExecuteCommandAsync(PluginPackageBundle bundle, JsonObject configuration, string[]? arguments = null);

    /// <summary>The runtime of a Lua service plugin for <see cref="SupervisedPlugin"/>.</summary>
    IPluginRuntime CreateServiceRuntime(PluginPackageBundle bundle, PluginContext context);

    /// <summary>The status fields of a Lua plugin (<c>runtime</c>, <c>confinement</c>, <c>lua</c> counters).</summary>
    JsonObject DescribeStatus(PluginManifest manifest);
}

/// <summary>
/// The agent's Lua plugin runtime. A plugin's script runs in-process in the shared MoonSharp sandbox
/// (<see cref="LuaSandbox"/>) with the native API of <c>docs/api/LUA_AGENT_API.md</c>, every privileged function gated
/// by the plugin's granted capabilities (declared in its signed manifest and allowed by <c>AllowedPluginCapabilities</c>).
/// Only installed, verified bundles run (an unsigned bundle only in plugin dev mode, as for process plugins); there is
/// no path that runs a script from anywhere else.
/// </summary>
public sealed class LuaPluginEngine : ILuaPluginEngine
{
    private readonly LuaPluginServices _services;
    private readonly string _dataRoot;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IPluginSecretProvider _secrets;
    private readonly ConcurrentDictionary<string, LuaPluginStats> _stats = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _commandGates = new(StringComparer.OrdinalIgnoreCase);

    public LuaPluginEngine(LuaPluginServices services, string dataRoot, ILoggerFactory loggerFactory, IPluginSecretProvider? secrets = null)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _dataRoot = dataRoot ?? throw new ArgumentNullException(nameof(dataRoot));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
        _secrets = secrets ?? new EnvironmentPluginSecretProvider();
    }

    /// <summary>The counters of a plugin (kept across its restarts while the agent runs).</summary>
    public LuaPluginStats StatsFor(string pluginId) => _stats.GetOrAdd(pluginId, _ => new LuaPluginStats());

    private bool UnsignedPluginsMayRun =>
#if HEIMDALL_DEV
        PluginDevMode.IsActive(_services.Configuration.Config);
#else
        false;
#endif

    private string? UnsignedRefusal(PluginManifest manifest) =>
        !manifest.IsSigned && !UnsignedPluginsMayRun
            ? "Security violation: unsigned plugins run only in plugin dev mode (a development build in the Development or Test environment)."
            : null;

    public IPluginRuntime CreateServiceRuntime(PluginPackageBundle bundle, PluginContext context)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(context);
        if (!PluginRuntimes.IsLua(bundle.Manifest)) throw new ArgumentException("Not a Lua plugin.", nameof(bundle));
        if (UnsignedRefusal(bundle.Manifest) is { } refusal) throw new InvalidOperationException(refusal);
        return new LuaServicePluginRuntime(bundle, new LuaApiContext(context, _services, StatsFor(context.PluginId), isService: true));
    }

    public async Task<PluginExecutionResult> ExecuteCommandAsync(PluginPackageBundle bundle, JsonObject configuration, string[]? arguments = null)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(configuration);
        var manifest = bundle.Manifest;
        string id = PluginIds.Shown(manifest.PluginId);
        PluginExecutionResult Fail(string message, ErrorCode code, int exitCode = -1) => new(false, id, exitCode, string.Empty, message, true, code);

        if (!PluginRuntimes.IsLua(manifest)) return Fail("Not a Lua plugin.", ErrorCode.InvalidInput);
        if (UnsignedRefusal(manifest) is { } refusal) return Fail(refusal, ErrorCode.PluginSignatureInvalid);

        var gate = _commandGates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0).ConfigureAwait(false))
            return Fail($"Plugin '{id}' is already running; run it again once that execution has finished.", ErrorCode.PluginExecutionDenied);
        try
        {
            var stats = StatsFor(id);
            stats.RecordRun(_services.Time.GetUtcNow());
            var context = CreateContext(manifest, configuration);
            var output = new LuaOutputBuffer(LuaLimits.MaxOutputLines, LuaLimits.MaxOutputChars);
            LuaPluginInstance instance;
            try
            {
                instance = LuaPluginInstance.Create(bundle, new LuaApiContext(context, _services, stats, isService: false), output);
            }
            catch (InvalidOperationException ex)
            {
                stats.RecordError(ex.Message, _services.Time.GetUtcNow());
                return Fail(ex.Message, ErrorCode.InvalidInput);
            }

            // A command run has the agent's execution timeout (PluginExecutionTimeoutSeconds) for the whole run.
            var budget = TimeSpan.FromSeconds(Math.Max(1, _services.Configuration.Config.PluginExecutionTimeoutSeconds));
            var started = _services.Time.GetTimestamp();
            var result = await instance.LoadAsync(budget, CancellationToken.None).ConfigureAwait(false);
            if (result.Success && instance.HasFunction("main"))
            {
                var left = budget - _services.Time.GetElapsedTime(started);
                var args = (arguments ?? Array.Empty<string>()).ToList();
                result = left > TimeSpan.Zero
                    ? await instance.CallAsync("main", left, CancellationToken.None, args).ConfigureAwait(false)
                    : LuaCallResult.Failed($"Script execution timed out after exceeding {budget.TotalSeconds:F1}s limit.", budgetExceeded: true);
            }

            string printed = output.ToString();
            if (!result.Success)
            {
                context.Logger.LogWarning("Lua command plugin '{PluginId}' failed: {Error}", id, result.Error);
                return new PluginExecutionResult(false, id, 1, printed, result.Error ?? "failed", true, ErrorCode.InternalError);
            }
            // Serialised outside the call's budgets: counted first (security review r9 N1).
            JsonNode? value = null;
            if (!result.Value.IsNil() && !LuaValues.TryToJsonNode(result.Value, LuaLimits.MaxReturnValueNodes, LuaLimits.MaxJsonChars, out value))
            {
                string tooLarge = $"The return value is larger than {LuaLimits.MaxJsonChars} characters.";
                context.Logger.LogWarning("Lua command plugin '{PluginId}' failed: {Error}", id, tooLarge);
                return new PluginExecutionResult(false, id, 1, printed, tooLarge, true, ErrorCode.InternalError);
            }
            string returned = value?.ToJsonString() ?? string.Empty;
            if (returned.Length > PluginSandboxService.MaxOutputChars)
                returned = returned[..PluginSandboxService.MaxOutputChars] + $"\n[output cut: {returned.Length - PluginSandboxService.MaxOutputChars} more characters were not kept]";
            string stdout = printed.Length == 0 ? returned : returned.Length == 0 ? printed : printed + "\n" + returned;
            context.Logger.LogInformation("Lua command plugin '{PluginId}' completed.", id);
            return new PluginExecutionResult(true, id, 0, stdout, string.Empty, true, ErrorCode.None);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The context of a command run, as <see cref="PluginHost.CreateContext"/> builds it for a service: the declared
    /// capabilities the agent's policy allows, the effective configuration, <c>&lt;data root&gt;/&lt;id&gt;/data</c>.
    /// </summary>
    private PluginContext CreateContext(PluginManifest manifest, JsonObject configuration)
    {
        var allowed = _services.Configuration.Config.AllowedPluginCapabilities ?? new List<string>();
        var granted = PluginCapabilityPolicy.Granted(manifest, allowed);
        return new PluginContext(manifest, granted, configuration, PluginDirectories.DataDirectory(_dataRoot, manifest.PluginId),
            _loggerFactory.CreateLogger($"Plugin.{manifest.PluginId}"), _secrets);
    }

    public JsonObject DescribeStatus(PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return DescribeStatus(manifest, StatsFor(manifest.PluginId));
    }

    /// <summary>
    /// <c>{ runtime: "lua", confinement: { level, mechanism: "lua-sandbox", applied: false, notEnforced, ... }, lua: { counters } }</c>.
    /// The confinement entry keeps the shape process plugins report, so the dashboards read it the same way.
    /// <c>applied</c> is false: no OS confinement is applied to a Lua plugin (it runs inside the agent with the agent's
    /// rights), and a declared file scope is opened with those rights; reporting it as applied would tell a reviewer the
    /// plugin is confined (security review r8 F1).
    /// </summary>
    public static JsonObject DescribeStatus(PluginManifest manifest, LuaPluginStats stats)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(stats);
        var notEnforced = new JsonArray("OS confinement (the Lua plugin runs inside the agent; the Lua sandbox and capability checks apply instead)");
        var scopes = PluginManifestRules.EffectiveCapabilities(manifest)
            .Where(c => PluginCapabilityNames.Parse(c) is var (name, scope) && PluginCapabilityPolicy.IsFileSystem(name) && !string.IsNullOrEmpty(scope))
            .ToList();
        if (scopes.Count > 0)
            notEnforced.Add($"File-system confinement: {string.Join(", ", scopes)} are opened with the agent's own rights (root / SYSTEM), limited only by the agent's path checks");
        return new JsonObject
        {
            ["runtime"] = PluginRuntimes.Lua,
            ["confinement"] = new JsonObject
            {
                ["level"] = PluginConfinementLevels.Effective(manifest),
                ["mechanism"] = LuaSandboxMechanism,
                ["applied"] = false,
                ["unconfinedByPolicy"] = false,
                ["notEnforced"] = notEnforced
            },
            ["lua"] = stats.ToJson()
        };
    }

    /// <summary>The <c>confinement.mechanism</c> a Lua plugin reports.</summary>
    public const string LuaSandboxMechanism = "lua-sandbox";
}
