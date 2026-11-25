namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading;

/// <summary>
/// Counters of one Lua plugin, kept by the engine across restarts of the plugin (a crash loop shows its overruns), and
/// reported in the plugin status as <c>extra.lua</c> (local API <c>/api/plugins</c>, inventory component <c>plugin:&lt;id&gt;</c>).
/// </summary>
public sealed class LuaPluginStats
{
    private readonly object _gate = new();
    private long _calls;
    private long _errors;
    private long _budgetOverruns;
    private long _ticks;
    private long _telemetrySamples;
    private long _droppedSamples;
    private long _droppedLogLines;
    private long _deniedCalls;
    private string? _lastError;
    private DateTimeOffset? _lastErrorUtc;
    private DateTimeOffset? _lastTickUtc;
    private DateTimeOffset? _lastRunUtc;
    private double? _lastCallMs;

    public long Calls => Interlocked.Read(ref _calls);
    public long Errors => Interlocked.Read(ref _errors);
    public long BudgetOverruns => Interlocked.Read(ref _budgetOverruns);
    public long Ticks => Interlocked.Read(ref _ticks);
    public long DroppedSamples => Interlocked.Read(ref _droppedSamples);
    public long DroppedLogLines => Interlocked.Read(ref _droppedLogLines);
    public long DeniedCalls => Interlocked.Read(ref _deniedCalls);

    public string? LastError { get { lock (_gate) return _lastError; } }
    public DateTimeOffset? LastTickUtc { get { lock (_gate) return _lastTickUtc; } }

    public void RecordCall(TimeSpan duration)
    {
        Interlocked.Increment(ref _calls);
        lock (_gate) _lastCallMs = Math.Round(duration.TotalMilliseconds, 1);
    }

    public void RecordError(string error, DateTimeOffset at)
    {
        Interlocked.Increment(ref _errors);
        lock (_gate)
        {
            _lastError = error;
            _lastErrorUtc = at;
        }
    }

    public void RecordBudgetOverrun(string error, DateTimeOffset at)
    {
        Interlocked.Increment(ref _budgetOverruns);
        RecordError(error, at);
    }

    public void RecordTick(DateTimeOffset at)
    {
        Interlocked.Increment(ref _ticks);
        lock (_gate) _lastTickUtc = at;
    }

    public void RecordRun(DateTimeOffset at)
    {
        lock (_gate) _lastRunUtc = at;
    }

    public void RecordSamples(int delivered, int dropped)
    {
        Interlocked.Add(ref _telemetrySamples, delivered);
        Interlocked.Add(ref _droppedSamples, dropped);
    }

    public void RecordDroppedLogLine() => Interlocked.Increment(ref _droppedLogLines);

    public void RecordDenied() => Interlocked.Increment(ref _deniedCalls);

    /// <summary>The <c>extra.lua</c> object of the plugin status.</summary>
    public JsonObject ToJson()
    {
        lock (_gate)
        {
            return new JsonObject
            {
                ["calls"] = Calls,
                ["errors"] = Errors,
                ["budgetOverruns"] = BudgetOverruns,
                ["ticks"] = Ticks,
                ["telemetrySamples"] = Interlocked.Read(ref _telemetrySamples),
                ["droppedSamples"] = DroppedSamples,
                ["droppedLogLines"] = DroppedLogLines,
                ["deniedCalls"] = DeniedCalls,
                ["lastError"] = _lastError,
                ["lastErrorUtc"] = Format(_lastErrorUtc),
                ["lastTickUtc"] = Format(_lastTickUtc),
                ["lastRunUtc"] = Format(_lastRunUtc),
                ["lastCallMs"] = _lastCallMs
            };
        }
    }

    private static string? Format(DateTimeOffset? at) => at?.ToString("o", CultureInfo.InvariantCulture);
}
