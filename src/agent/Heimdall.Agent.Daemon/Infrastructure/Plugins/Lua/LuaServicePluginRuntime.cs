namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Heimdall.Lua.Sandbox;
using Microsoft.Extensions.Logging;
using MoonSharp.Interpreter;

/// <summary>
/// One run of a Lua service plugin under <see cref="SupervisedPlugin"/>. Event model (every handler optional):
/// <list type="number">
/// <item>the entrypoint's top-level code runs once (it defines the handlers), then <c>on_start()</c>;</item>
/// <item><c>on_tick(dt)</c> every <c>Lua.TickIntervalMs</c> (<c>dt</c> = seconds since the previous tick or the start);</item>
/// <item><c>on_telemetry(sample)</c> for each PLC point whose value or timestamp changed (polled every
/// <see cref="LuaLimits.TelemetryPollInterval"/>; capability <c>plc.read</c>);</item>
/// <item><c>on_action(name, args)</c> for <c>POST /api/plugins/{id}/actions/{name}</c> and <c>PLUGIN_CONTROL action</c>;
/// its return value is the action's data;</item>
/// <item><c>on_stop()</c> when the plugin is stopped (operator, configuration change, agent shutdown), with at most
/// <see cref="LuaLimits.StopBudget"/>.</item>
/// </list>
/// Each call has the plugin's call budget. A failing load or <c>on_start</c>, and any budget overrun (time, memory, a
/// host call that does not return), end the run as a crash: the supervisor restarts it with back-off and gives it up
/// as a crash loop. A Lua error in <c>on_tick</c> / <c>on_telemetry</c> / <c>on_action</c> is reported (status
/// <c>extra.lua.lastError</c>, the log) and the plugin keeps running. A stop cancels a running call at its next
/// instruction.
/// </summary>
public sealed class LuaServicePluginRuntime : IPluginRuntime, IPluginActionHandler
{
    private readonly PluginPackageBundle _bundle;
    private readonly LuaApiContext _ctx;
    private readonly TimeSpan _budget;
    private readonly TimeSpan _tickInterval;
    private readonly Dictionary<string, (object? Value, DateTimeOffset Timestamp, bool Good)> _seen = new(StringComparer.Ordinal);
    private LuaPluginInstance? _instance;

    public LuaServicePluginRuntime(PluginPackageBundle bundle, LuaApiContext ctx)
    {
        _bundle = bundle ?? throw new ArgumentNullException(nameof(bundle));
        _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));
        _budget = PluginLuaOptions.CallBudget(bundle.Manifest.Lua);
        _tickInterval = PluginLuaOptions.TickInterval(bundle.Manifest.Lua);
    }

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var instance = LuaPluginInstance.Create(_bundle, _ctx, output: null);
        _instance = instance;
        var time = _ctx.Services.Time;
        Check(await instance.LoadAsync(_budget, stoppingToken).ConfigureAwait(false), "loading " + _bundle.Manifest.Entrypoint, stoppingToken, fatal: true);
        if (instance.HasFunction("on_start"))
            Check(await instance.CallAsync("on_start", _budget, stoppingToken).ConfigureAwait(false), "on_start", stoppingToken, fatal: true);

        bool ticks = instance.HasFunction("on_tick");
        bool samples = instance.HasFunction("on_telemetry") && _ctx.Allows("on_telemetry", PluginCapabilityNames.PlcRead);
        long lastTick = time.GetTimestamp();
        var nextTick = ticks ? _tickInterval : Timeout.InfiniteTimeSpan;
        var nextPoll = samples ? TimeSpan.Zero : Timeout.InfiniteTimeSpan;
        long origin = time.GetTimestamp();
        if (samples) Prime();

        try
        {
            while (true)
            {
                var now = time.GetElapsedTime(origin);
                var due = Min(nextTick, nextPoll);
                var wait = due == Timeout.InfiniteTimeSpan ? Timeout.InfiniteTimeSpan : due - now;
                if (wait > TimeSpan.Zero || wait == Timeout.InfiniteTimeSpan)
                    await Task.Delay(wait, time, stoppingToken).ConfigureAwait(false);
                stoppingToken.ThrowIfCancellationRequested();
                now = time.GetElapsedTime(origin);

                if (samples && now >= nextPoll)
                {
                    nextPoll = now + LuaLimits.TelemetryPollInterval;
                    var changed = ChangedSamples(out int dropped);
                    foreach (var sample in changed)
                    {
                        Check(await instance.CallAsync("on_telemetry", _budget, stoppingToken, sample).ConfigureAwait(false), "on_telemetry", stoppingToken, fatal: false);
                    }
                    if (dropped > 0) _ctx.Stats.RecordSamples(0, dropped);
                }

                if (ticks && now >= nextTick)
                {
                    nextTick = now + _tickInterval;
                    long tickAt = time.GetTimestamp();
                    double dt = time.GetElapsedTime(lastTick, tickAt).TotalSeconds;
                    lastTick = tickAt;
                    _ctx.Stats.RecordTick(time.GetUtcNow());
                    Check(await instance.CallAsync("on_tick", _budget, stoppingToken, dt).ConfigureAwait(false), "on_tick", stoppingToken, fatal: false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            if (instance.Dead == null && instance.HasFunction("on_stop"))
            {
                var stopBudget = _budget < LuaLimits.StopBudget ? _budget : LuaLimits.StopBudget;
                var stopped = await instance.CallAsync("on_stop", stopBudget, CancellationToken.None).ConfigureAwait(false);
                if (!stopped.Success && _ctx.TryLog()) _ctx.Logger.LogWarning("Lua plugin '{PluginId}': on_stop failed: {Error}", _ctx.PluginId, stopped.Error);
            }
            throw;
        }
    }

    /// <summary>
    /// Records a failed call: a budget overrun (the instance is dead) or a failure of the load / on_start ends the run as a
    /// crash; a Lua error in an event handler is logged and the plugin goes on. A cancelled call is the stop.
    /// </summary>
    private void Check(LuaCallResult result, string what, CancellationToken stoppingToken, bool fatal)
    {
        if (result.Success) return;
        if (result.Cancelled || stoppingToken.IsCancellationRequested) throw new OperationCanceledException(stoppingToken);
        string message = $"{what}: {result.Error}";
        if (result.BudgetExceeded || fatal || _instance?.Dead != null) throw new LuaPluginException(message);
        // on_tick / on_telemetry fail again on every tick or sample: through the plugin's log rate limit (r9 N4).
        if (_ctx.TryLog()) _ctx.Logger.LogWarning("Lua plugin '{PluginId}' {What} failed: {Error}", _ctx.PluginId, what, result.Error);
    }

    /// <summary>Remembers the current samples, so on_telemetry sees changes from the start on, not every point once.</summary>
    private void Prime()
    {
        foreach (var point in PlcLuaApi.Points(_ctx)) _seen[point.Symbol] = (point.Sample.Value, point.Sample.Timestamp, point.Sample.IsGood);
    }

    /// <summary>The PLC samples that changed since the last poll (value, quality or timestamp), at most <see cref="LuaLimits.MaxSamplesPerPoll"/>.</summary>
    private List<Dictionary<string, object?>> ChangedSamples(out int dropped)
    {
        var changed = new List<Dictionary<string, object?>>();
        dropped = 0;
        foreach (var point in PlcLuaApi.Points(_ctx))
        {
            var current = (point.Sample.Value, point.Sample.Timestamp, point.Sample.IsGood);
            if (_seen.TryGetValue(point.Symbol, out var previous) && Equals(previous.Value, current.Value)
                && previous.Timestamp == current.Timestamp && previous.Good == current.IsGood) continue;
            _seen[point.Symbol] = current;
            if (changed.Count >= LuaLimits.MaxSamplesPerPoll) { dropped++; continue; }
            changed.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["symbol"] = point.Symbol,
                ["driver"] = point.Driver,
                ["field"] = point.Sample.Field,
                ["kind"] = point.Kind,
                ["value"] = point.Sample.Value,
                ["good"] = point.Sample.IsGood && point.Sample.Value != null,
                ["timestamp"] = LuaApiContext.Iso(point.Sample.Timestamp)
            });
        }
        _ctx.Stats.RecordSamples(changed.Count, 0);
        return changed;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) =>
        a == Timeout.InfiniteTimeSpan ? b : b == Timeout.InfiniteTimeSpan ? a : a < b ? a : b;

    public Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        var instance = _instance;
        if (instance == null) return Task.FromResult(PluginHealth.Unhealthy("The Lua plugin is not loaded."));
        if (instance.Dead is { } dead) return Task.FromResult(PluginHealth.Unhealthy(dead));
        if (instance.IsStuck) return Task.FromResult(PluginHealth.Unhealthy("A call has not returned within its budget."));
        return Task.FromResult(PluginHealth.Healthy);
    }

    /// <summary>Abandons the instance (a stop that did not end the run in time): a running call stops at its next instruction.</summary>
    public void Kill() => _instance?.Abandon("Killed: the plugin did not stop in time.");

    public JsonObject? DescribeStatus() => LuaPluginEngine.DescribeStatus(_bundle.Manifest, _ctx.Stats);

    public async Task<PluginOperationResult> InvokeAsync(string action, JsonObject? arguments, CancellationToken cancellationToken)
    {
        var instance = _instance;
        if (instance == null || instance.Dead != null)
            return new PluginOperationResult(false, $"Lua plugin '{_ctx.PluginId}' is not running.", ErrorCode: ErrorCode.InvalidInput);
        if (!instance.HasFunction("on_action"))
            return new PluginOperationResult(false, $"Lua plugin '{_ctx.PluginId}' has no actions (no on_action function).", ErrorCode: ErrorCode.InvalidInput);
        var result = await instance.CallAsync("on_action", _budget, cancellationToken, action, arguments ?? new JsonObject()).ConfigureAwait(false);
        if (!result.Success)
            return new PluginOperationResult(false, $"Action '{action}' failed: {result.Error}", ErrorCode: ErrorCode.InternalError);
        if (!LuaValues.TryToJsonNode(result.Value, LuaLimits.MaxReturnValueNodes, LuaLimits.MaxJsonChars, out var data))
            return new PluginOperationResult(false, $"Action '{action}' failed: the result is larger than {LuaLimits.MaxJsonChars} characters.", ErrorCode: ErrorCode.InternalError);
        return new PluginOperationResult(true, $"Action '{action}' done.")
        {
            Data = data as JsonObject ?? (data == null ? null : new JsonObject { ["result"] = data })
        };
    }
}

/// <summary>A Lua plugin run that ended with an error (load, on_start, a budget overrun): a crash for the supervisor.</summary>
public sealed class LuaPluginException : Exception
{
    public LuaPluginException(string message) : base(message) { }
}
