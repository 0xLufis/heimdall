namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Generic;

/// <summary>One metric value a Lua plugin emitted.</summary>
public sealed record LuaMetricValue(string Source, string Key, double Value, string? Unit, DateTimeOffset Timestamp);

/// <summary>
/// The latest value of every metric the agent's Lua plugins emitted (<c>telemetry.emit</c>), per plugin (source) and key,
/// for <c>telemetry.latest</c>. In memory only (an agent restart forgets it), bounded by <see cref="MaxKeys"/> in all and
/// <see cref="MaxKeysPerSource"/> per plugin. Eviction goes by the order the agent received the values, never by the
/// timestamp a plugin chose, and takes from the plugin that adds the key when it is at its own quota, else from the
/// plugin holding the most keys (security review r8 F10: evicting the oldest timestamp let one plugin, emitting keys
/// stamped in the future, push every other plugin's values out; each eviction also sorted all 10,000 entries).
/// </summary>
public sealed class LuaTelemetryHub
{
    public const int MaxKeys = 10_000;
    public const int MaxKeysPerSource = 1_000;

    private readonly object _gate = new();
    private readonly Dictionary<string, SourceEntries> _sources = new(StringComparer.Ordinal);
    private int _count;

    private sealed class SourceEntries
    {
        public Dictionary<string, LinkedListNode<LuaMetricValue>> Index { get; } = new(StringComparer.Ordinal);
        public LinkedList<LuaMetricValue> Order { get; } = new();   // least recently written first
    }

    /// <summary>Keys held in all.</summary>
    public int Count
    {
        get
        {
            lock (_gate) return _count;
        }
    }

    public void Record(LuaMetricValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            if (!_sources.TryGetValue(value.Source, out var source))
            {
                source = new SourceEntries();
                _sources[value.Source] = source;
            }
            if (source.Index.TryGetValue(value.Key, out var existing))
            {
                source.Order.Remove(existing);
                source.Index[value.Key] = source.Order.AddLast(value);
                return;
            }
            if (source.Index.Count >= MaxKeysPerSource) EvictOldest(source);
            else if (_count >= MaxKeys) EvictOldest(Largest());
            source.Index[value.Key] = source.Order.AddLast(value);
            _count++;
        }
    }

    /// <summary>The latest value of <paramref name="key"/> emitted by <paramref name="source"/>, or null.</summary>
    public LuaMetricValue? Latest(string source, string key)
    {
        lock (_gate)
        {
            return _sources.TryGetValue(source, out var entries) && entries.Index.TryGetValue(key, out var node) ? node.Value : null;
        }
    }

    private SourceEntries Largest()
    {
        SourceEntries? largest = null;
        foreach (var entries in _sources.Values)
        {
            if (largest == null || entries.Index.Count > largest.Index.Count) largest = entries;
        }
        return largest!;
    }

    private void EvictOldest(SourceEntries source)
    {
        var oldest = source.Order.First;
        if (oldest == null) return;
        source.Order.RemoveFirst();
        source.Index.Remove(oldest.Value.Key);
        _count--;
    }
}
