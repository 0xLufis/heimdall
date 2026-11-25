namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;

/// <summary>
/// Token bucket: <c>burst</c> calls at once, refilled at <c>perSecond</c>. Bounds what one Lua plugin can push into the
/// agent's shared paths (log, telemetry and event queues) however fast its script loops. Thread-safe; monotonic clock.
/// </summary>
public sealed class LuaRateLimiter
{
    private readonly object _gate = new();
    private readonly double _perSecond;
    private readonly double _burst;
    private readonly TimeProvider _time;
    private double _tokens;
    private long _last;

    public LuaRateLimiter(double perSecond, double burst, TimeProvider? time = null)
    {
        _perSecond = perSecond;
        _burst = burst;
        _time = time ?? TimeProvider.System;
        _tokens = burst;
        _last = _time.GetTimestamp();
    }

    /// <summary>Takes <paramref name="count"/> tokens; false (nothing taken) when there are not enough.</summary>
    public bool TryTake(int count = 1)
    {
        lock (_gate)
        {
            long now = _time.GetTimestamp();
            _tokens = Math.Min(_burst, _tokens + _time.GetElapsedTime(_last, now).TotalSeconds * _perSecond);
            _last = now;
            if (_tokens < count) return false;
            _tokens -= count;
            return true;
        }
    }
}
