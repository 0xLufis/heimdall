namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Concurrent;
using System.Linq;

/// <summary>One metric value a Lua plugin emitted.</summary>
public sealed record LuaMetricValue(string Source, string Key, double Value, string? Unit, DateTimeOffset Timestamp);

/// <summary>
/// The latest value of every metric the agent's Lua plugins emitted (<c>telemetry.emit</c>), keyed
/// <c>&lt;plugin id&gt;:&lt;key&gt;</c>, for <c>telemetry.latest</c>. In memory only (an agent restart forgets it), bounded by
/// <see cref="MaxKeys"/>: a new key beyond it replaces the least recently written one.
/// </summary>
public sealed class LuaTelemetryHub
{
    public const int MaxKeys = 10_000;

    private readonly ConcurrentDictionary<string, LuaMetricValue> _latest = new(StringComparer.Ordinal);

    public void Record(LuaMetricValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _latest[value.Source + ":" + value.Key] = value;
        if (_latest.Count > MaxKeys)
        {
            var oldest = _latest.OrderBy(p => p.Value.Timestamp).Take(_latest.Count - MaxKeys).Select(p => p.Key).ToList();
            foreach (var key in oldest) _latest.TryRemove(key, out _);
        }
    }

    /// <summary>The latest value of <c>&lt;source&gt;:&lt;key&gt;</c>, or null.</summary>
    public LuaMetricValue? Latest(string source, string key) =>
        _latest.TryGetValue(source + ":" + key, out var value) ? value : null;
}
