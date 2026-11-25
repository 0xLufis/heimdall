namespace Heimdall.Shared.Entities;

using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;

/// <summary>How a <see cref="LuaScriptSchedule"/> defines its occurrences.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LuaScheduleKind>))]
public enum LuaScheduleKind
{
    /// <summary>A 5-field cron expression (minute hour day-of-month month day-of-week) in the schedule's time zone.</summary>
    Cron = 0,
    /// <summary>A fixed interval, aligned to the start of the window (or the Unix epoch without one).</summary>
    Interval = 1
}

/// <summary>What the runner does with an occurrence it noticed late (backend down, script inactive, paused).</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LuaMissedRunPolicy>))]
public enum LuaMissedRunPolicy
{
    /// <summary>Record the missed occurrences as one Skipped run and wait for the next regular one.</summary>
    Skip = 0,
    /// <summary>Run once on catch-up (however many occurrences were missed), then continue normally.</summary>
    RunOnce = 1
}

[JsonConverter(typeof(JsonStringEnumConverter<LuaScriptRunStatus>))]
public enum LuaScriptRunStatus
{
    Running = 0,
    Succeeded = 1,
    Failed = 2,
    TimedOut = 3,
    Skipped = 4
}

/// <summary>What started a recorded run.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<LuaScriptRunTrigger>))]
public enum LuaScriptRunTrigger
{
    /// <summary>A regular occurrence of the schedule.</summary>
    Schedule = 0,
    /// <summary>A late occurrence run once under <see cref="LuaMissedRunPolicy.RunOnce"/>.</summary>
    CatchUp = 1,
    /// <summary>"Run now" from the UI / API.</summary>
    RunNow = 2
}

/// <summary>
/// The schedule of a <see cref="LuaScriptTriggerType.Scheduled"/> script (one per script). The hosted
/// <c>LuaScheduleRunner</c> claims a due schedule by advancing <see cref="NextRunAt"/> and taking the lease in one
/// optimistic-concurrency update (<see cref="Version"/>), so several backend instances never run the same
/// occurrence twice; the lease also keeps a long run from overlapping the next occurrence.
/// </summary>
[Table("lua_script_schedules", Schema = "backend")]
[Index(nameof(Enabled), nameof(NextRunAt))]
[Index(nameof(OrganizationId))]
public class LuaScriptSchedule
{
    /// <summary>The scheduled script (also the key: one schedule per script).</summary>
    [Key]
    public Guid ScriptId { get; set; }

    /// <summary>Copied from the script (null = global script): tenant filter and SignalR audience.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public LuaScheduleKind Kind { get; set; } = LuaScheduleKind.Cron;

    /// <summary>5-field cron expression (<see cref="LuaScheduleKind.Cron"/>).</summary>
    [MaxLength(128)]
    public string? CronExpression { get; set; }

    /// <summary>Interval in seconds (<see cref="LuaScheduleKind.Interval"/>).</summary>
    public int? IntervalSeconds { get; set; }

    /// <summary>IANA time zone the cron expression is evaluated in (DST aware).</summary>
    [Required, MaxLength(64)]
    public string TimeZoneId { get; set; } = "UTC";

    /// <summary>No occurrence before this instant (optional).</summary>
    public DateTimeOffset? StartsAt { get; set; }

    /// <summary>No occurrence after this instant (optional).</summary>
    public DateTimeOffset? EndsAt { get; set; }

    /// <summary>False = paused: no occurrence runs (run now still works).</summary>
    public bool Enabled { get; set; } = true;

    public LuaMissedRunPolicy MissedRunPolicy { get; set; } = LuaMissedRunPolicy.Skip;

    /// <summary>Wall-clock budget of one run in seconds (the sandbox's MaxExecutionTime for this script).</summary>
    public int TimeoutSeconds { get; set; } = 30;

    /// <summary>Optional station (machine) ids passed to the script as <c>context_target_station_ids</c>.</summary>
    [NotMapped]
    public List<string> TargetStationIds
    {
        get => ReadList(TargetStationIdsJson);
        set => TargetStationIdsJson = WriteList(value);
    }

    /// <summary>Optional machine group ids passed to the script as <c>context_target_machine_group_ids</c>.</summary>
    [NotMapped]
    public List<string> TargetMachineGroupIds
    {
        get => ReadList(TargetMachineGroupIdsJson);
        set => TargetMachineGroupIdsJson = WriteList(value);
    }

    [JsonIgnore]
    public string? TargetStationIdsJson { get; set; }

    [JsonIgnore]
    public string? TargetMachineGroupIdsJson { get; set; }

    /// <summary>
    /// The user scheduled runs execute as: the last editor of the schedule (<c>auth.user.id</c>); null = the
    /// script's own run-as user.
    /// </summary>
    [MaxLength(128)]
    public string? RunAsUserId { get; set; }

    [MaxLength(255)]
    public string? RunAsUserName { get; set; }

    /// <summary>Next occurrence to run; null when the window has ended (or the expression never fires again).</summary>
    public DateTimeOffset? NextRunAt { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }

    public LuaScriptRunStatus? LastRunStatus { get; set; }

    /// <summary>Instance currently running the script (null = not running).</summary>
    [MaxLength(128)]
    public string? LeaseOwner { get; set; }

    /// <summary>When the lease lapses if its owner never releases it (crashed instance).</summary>
    public DateTimeOffset? LeaseExpiresAt { get; set; }

    /// <summary>Optimistic concurrency token, renewed by every change (claims, releases, edits).</summary>
    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [MaxLength(255)]
    public string? UpdatedBy { get; set; }

    private static List<string> ReadList(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new List<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (JsonException)
        {
            return new List<string>();
        }
    }

    private static string? WriteList(List<string>? values) =>
        values == null || values.Count == 0 ? null : JsonSerializer.Serialize(values);
}

/// <summary>History of scheduled / run-now executions of a Lua script (bounded per script and by age).</summary>
[Table("lua_script_runs", Schema = "backend")]
[Index(nameof(ScriptId), nameof(StartedAt))]
[Index(nameof(StartedAt))]
[Index(nameof(OrganizationId))]
public class LuaScriptRun
{
    /// <summary>Most characters of print output kept per run.</summary>
    public const int MaxOutputLength = 8000;

    /// <summary>Most characters of an error kept per run.</summary>
    public const int MaxErrorLength = 4000;

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ScriptId { get; set; }

    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public LuaScriptRunTrigger Trigger { get; set; }

    /// <summary>The occurrence the run belongs to (null for run now).</summary>
    public DateTimeOffset? ScheduledFor { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public LuaScriptRunStatus Status { get; set; } = LuaScriptRunStatus.Running;

    public long DurationMs { get; set; }

    /// <summary>Print output (truncated to <see cref="MaxOutputLength"/>).</summary>
    [MaxLength(MaxOutputLength)]
    public string? Output { get; set; }

    [MaxLength(MaxErrorLength)]
    public string? Error { get; set; }

    /// <summary>Writes (status changes, tickets, group edits, telemetry, custom fields) the run applied successfully.</summary>
    public int WritesApplied { get; set; }

    /// <summary>Backend instance that executed the run.</summary>
    [MaxLength(128)]
    public string? InstanceId { get; set; }

    /// <summary>User that asked for a run now (null for scheduled runs).</summary>
    [MaxLength(255)]
    public string? TriggeredBy { get; set; }

    /// <summary>Name of the user the run executed as (null: a script without a run-as user).</summary>
    [MaxLength(255)]
    public string? RunAs { get; set; }

    public static string? Truncate(string? value, int max) =>
        value == null || value.Length <= max ? value : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value, max - 1) + "…";
}
