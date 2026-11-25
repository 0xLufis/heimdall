namespace Heimdall.Agent.Daemon.Infrastructure;

using System;

/// <summary>
/// Decides which failures of a retried operation (the broker connection) deserve a warning: the first of a
/// series and then one reminder per <see cref="ReminderInterval"/>; the rest go to Debug. As a Windows
/// service every warning lands in the Application event log, and an unreachable broker otherwise wrote an
/// Error with the full exception there every 10-20 s. Thread-safe.
/// </summary>
public sealed class RepeatedFailureLog
{
    public static readonly TimeSpan DefaultReminderInterval = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private int _failures;
    private DateTimeOffset _failingSince;
    private DateTimeOffset _lastWarning;

    public RepeatedFailureLog(TimeSpan? reminderInterval = null, TimeProvider? clock = null)
    {
        ReminderInterval = reminderInterval ?? DefaultReminderInterval;
        _clock = clock ?? TimeProvider.System;
    }

    public TimeSpan ReminderInterval { get; }

    /// <summary>Failures since the last success.</summary>
    public int ConsecutiveFailures { get { lock (_gate) return _failures; } }

    /// <summary>Records a failure. True when it should be logged as a warning (first of the series, or a reminder).</summary>
    public bool Fail(out int consecutiveFailures, out DateTimeOffset failingSinceUtc)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            if (_failures++ == 0) _failingSince = now;
            consecutiveFailures = _failures;
            failingSinceUtc = _failingSince;

            if (_failures == 1 || now - _lastWarning >= ReminderInterval)
            {
                _lastWarning = now;
                return true;
            }
            return false;
        }
    }

    /// <summary>Records a success. Returns the failures it ended (0 when there were none) and how long they lasted.</summary>
    public int Succeed(out TimeSpan outage)
    {
        lock (_gate)
        {
            int ended = _failures;
            outage = ended > 0 ? _clock.GetUtcNow() - _failingSince : TimeSpan.Zero;
            _failures = 0;
            return ended;
        }
    }
}
