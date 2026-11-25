namespace Heimdall.Backend.Api.Services.LuaScheduling;

/// <summary>Configuration of scheduled Lua scripts (section <c>Lua:Scheduling</c>).</summary>
public sealed class LuaScheduleOptions
{
    public const string SectionName = "Lua:Scheduling";

    /// <summary>False: this instance runs no scheduled occurrences (the endpoints, run now included, still work).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds between two scheduling rounds.</summary>
    public int TickSeconds { get; set; } = 15;

    /// <summary>
    /// IANA zone of schedules saved without one when the script has no organisation or its organisation
    /// chose no zone (<c>organization_settings.time_zone</c> comes first).
    /// </summary>
    public string DefaultTimeZone { get; set; } = "UTC";

    /// <summary>Shortest allowed interval (cron expressions fire at most once a minute anyway).</summary>
    public int MinIntervalSeconds { get; set; } = 60;

    public int DefaultTimeoutSeconds { get; set; } = 30;

    /// <summary>Largest time budget a schedule may give one run.</summary>
    public int MaxTimeoutSeconds { get; set; } = 300;

    /// <summary>Scheduled runs this instance executes at the same time.</summary>
    public int MaxConcurrentRuns { get; set; } = 4;

    /// <summary>An occurrence noticed later than this is a missed run (handled by the schedule's missed-run policy).</summary>
    public int MissedRunGraceSeconds { get; set; } = 90;

    /// <summary>Most runs kept per script (older ones are deleted).</summary>
    public int MaxRunsPerScript { get; set; } = 200;

    /// <summary>Runs older than this are deleted (0 = keep by count only).</summary>
    public int RunRetentionDays { get; set; } = 30;

    /// <summary>Lease owner name of this instance; empty = host name, process id and a random suffix.</summary>
    public string? InstanceId { get; set; }

    /// <summary>
    /// Seconds between two runs of the <see cref="Heimdall.Shared.Entities.LuaScriptTriggerType.SlaPreventiveCheck"/> scripts
    /// (0 = never; <c>POST /api/v1/lua/sla/evaluate</c> still runs them). One instance per interval runs them.
    /// </summary>
    public int SlaCheckIntervalSeconds { get; set; } = DefaultSlaCheckIntervalSeconds;

    /// <summary>Default of <see cref="SlaCheckIntervalSeconds"/>: five minutes.</summary>
    public const int DefaultSlaCheckIntervalSeconds = 300;

    internal TimeSpan Tick => TimeSpan.FromSeconds(Math.Max(1, TickSeconds));
    /// <summary>The SLA check interval; null when switched off. Never shorter than a scheduling round.</summary>
    internal TimeSpan? SlaCheckInterval => SlaCheckIntervalSeconds <= 0 ? null : TimeSpan.FromSeconds(Math.Max(Math.Max(1, TickSeconds), SlaCheckIntervalSeconds));
    internal TimeSpan MissedRunGrace => TimeSpan.FromSeconds(Math.Max(TickSeconds * 2, MissedRunGraceSeconds));
}
