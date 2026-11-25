namespace Heimdall.Backend.Api.Dtos;

using Heimdall.Shared.Entities;

/// <summary>When a scheduled Lua script runs (shared by the schedule upsert and the preview).</summary>
public class LuaScheduleDefinitionDto
{
    public LuaScheduleKind Kind { get; set; } = LuaScheduleKind.Cron;
    /// <summary>5-field cron expression (minute hour day-of-month month day-of-week), e.g. <c>*/5 * * * *</c>.</summary>
    public string? CronExpression { get; set; }
    /// <summary>Interval in seconds (kind Interval), at least <c>Lua:Scheduling:MinIntervalSeconds</c>.</summary>
    public int? IntervalSeconds { get; set; }
    /// <summary>
    /// IANA time zone; empty = the zone of the script's organisation (<c>organization_settings.time_zone</c>),
    /// else <c>Lua:Scheduling:DefaultTimeZone</c>, UTC by default.
    /// </summary>
    public string? TimeZone { get; set; }
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
}

/// <summary>PUT /api/v1/lua/scripts/{id}/schedule.</summary>
public sealed class UpsertLuaScheduleRequestDto : LuaScheduleDefinitionDto
{
    public bool Enabled { get; set; } = true;
    public LuaMissedRunPolicy MissedRunPolicy { get; set; } = LuaMissedRunPolicy.Skip;
    /// <summary>Time budget of one run in seconds; null = the default (<c>Lua:Scheduling:DefaultTimeoutSeconds</c>).</summary>
    public int? TimeoutSeconds { get; set; }
    public List<string>? TargetStationIds { get; set; }
    public List<string>? TargetMachineGroupIds { get; set; }
}

/// <summary>POST /api/v1/lua/schedules/preview.</summary>
public sealed class LuaSchedulePreviewRequestDto : LuaScheduleDefinitionDto
{
    /// <summary>Organisation whose zone applies when <c>timeZone</c> is empty (the script's); default: the caller's active one.</summary>
    public string? OrganizationId { get; set; }
    /// <summary>How many upcoming runs to return (1-20, default 5).</summary>
    public int? Count { get; set; }
}

public sealed class LuaSchedulePreviewDto
{
    public string TimeZone { get; set; } = "UTC";
    public IReadOnlyList<DateTimeOffset> NextRuns { get; set; } = Array.Empty<DateTimeOffset>();
}

/// <summary>A script's schedule (or the defaults of a script without one: <see cref="Configured"/> false).</summary>
public sealed class LuaScheduleDto
{
    public Guid ScriptId { get; set; }
    public string ScriptName { get; set; } = string.Empty;
    public string? OrganizationId { get; set; }
    /// <summary>The script's trigger is Scheduled: only then does the runner execute the schedule.</summary>
    public bool ScriptScheduled { get; set; }
    public bool ScriptActive { get; set; }
    /// <summary>False: the script has no saved schedule; the other fields are the defaults.</summary>
    public bool Configured { get; set; }
    public LuaScheduleKind Kind { get; set; }
    public string? CronExpression { get; set; }
    public int? IntervalSeconds { get; set; }
    public string TimeZone { get; set; } = "UTC";
    /// <summary>The user scheduled runs execute as: the schedule's last editor, else the script's run-as user; null = none (restricted run).</summary>
    public string? RunAsUserId { get; set; }
    public string? RunAsUserName { get; set; }
    /// <summary>Scheduled runs execute as the built-in system user (a premade script nobody saved or scheduled yet).</summary>
    public bool RunAsIsSystem => Heimdall.Shared.Entities.LuaSystemUser.Is(RunAsUserId);
    /// <summary>The zone a schedule of this script gets when saved without one (its organisation's zone).</summary>
    public string DefaultTimeZone { get; set; } = "UTC";
    public DateTimeOffset? StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public bool Enabled { get; set; }
    public LuaMissedRunPolicy MissedRunPolicy { get; set; }
    public int TimeoutSeconds { get; set; }
    public int MaxTimeoutSeconds { get; set; }
    public IReadOnlyList<string> TargetStationIds { get; set; } = Array.Empty<string>();
    public IReadOnlyList<string> TargetMachineGroupIds { get; set; } = Array.Empty<string>();
    public DateTimeOffset? NextRunAt { get; set; }
    public DateTimeOffset? LastRunAt { get; set; }
    public LuaScriptRunStatus? LastRunStatus { get; set; }
    /// <summary>A run currently holds the schedule's lease.</summary>
    public bool Running { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

/// <summary>One recorded run (also the payload of the <c>LuaScriptRunFinished</c> SignalR event).</summary>
public sealed class LuaScriptRunDto
{
    public Guid Id { get; set; }
    public Guid ScriptId { get; set; }
    public string? ScriptName { get; set; }
    public string? OrganizationId { get; set; }
    public LuaScriptRunTrigger Trigger { get; set; }
    public DateTimeOffset? ScheduledFor { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public LuaScriptRunStatus Status { get; set; }
    public long DurationMs { get; set; }
    public string? Output { get; set; }
    public string? Error { get; set; }
    public int WritesApplied { get; set; }
    public string? TriggeredBy { get; set; }
    /// <summary>Name of the user the run executed (or was refused) as; null for a script without a run-as user.</summary>
    public string? RunAs { get; set; }

    public static LuaScriptRunDto From(LuaScriptRun run, string? scriptName = null) => new()
    {
        Id = run.Id,
        ScriptId = run.ScriptId,
        ScriptName = scriptName,
        OrganizationId = run.OrganizationId,
        Trigger = run.Trigger,
        ScheduledFor = run.ScheduledFor,
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt,
        Status = run.Status,
        DurationMs = run.DurationMs,
        Output = run.Output,
        Error = run.Error,
        WritesApplied = run.WritesApplied,
        TriggeredBy = run.TriggeredBy,
        RunAs = run.RunAs
    };
}

/// <summary>A page of a script's run history, newest first.</summary>
public sealed class LuaScriptRunPageDto
{
    public IReadOnlyList<LuaScriptRunDto> Items { get; set; } = Array.Empty<LuaScriptRunDto>();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}
