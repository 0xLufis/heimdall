namespace Heimdall.Backend.Api.Services.LuaScheduling;

using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Data;
using Heimdall.Shared.Time;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

/// <summary>
/// Schedules and run history of Lua scripts for the API (request scope: the request's <see cref="AppDbContext"/>
/// carries the caller's tenant filter, so a tenant only sees its own and global scripts; changing a global
/// script's schedule is refused for tenants like changing the script).
/// </summary>
public sealed class LuaScheduleService
{
    public const int MaxPreviewCount = 20;
    public const int MaxTargets = 100;
    public const int MaxPageSize = 100;

    private readonly AppDbContext _db;
    private readonly LuaScheduleRunner _runner;
    private readonly LuaScheduleOptions _options;
    private readonly TimeProvider _clock;

    public LuaScheduleService(AppDbContext db, LuaScheduleRunner runner, IOptions<LuaScheduleOptions> options, TimeProvider? clock = null)
    {
        _db = db;
        _runner = runner;
        _options = options.Value;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The zone of scripts without an organisation, and of organisations that chose none.</summary>
    private string DefaultTimeZone => string.IsNullOrWhiteSpace(_options.DefaultTimeZone) ? OrganizationTimeZones.DefaultId : _options.DefaultTimeZone;

    /// <summary>
    /// The zone a schedule gets when none is given: the zone of the script's organisation
    /// (<c>organization_settings.time_zone</c>), else <c>Lua:Scheduling:DefaultTimeZone</c>, else UTC.
    /// </summary>
    private async Task<string> DefaultTimeZoneForAsync(string? organizationId, CancellationToken cancellationToken) =>
        await _db.FindOrganizationTimeZoneIdAsync(organizationId, cancellationToken) ?? DefaultTimeZone;

    private Task<LuaScriptRecord?> VisibleScriptAsync(Guid scriptId, CancellationToken cancellationToken) =>
        _db.LuaScripts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == scriptId, cancellationToken);

    /// <summary>The script's schedule (defaults when it has none); null when the script is not visible.</summary>
    public async Task<LuaScheduleDto?> GetAsync(Guid scriptId, CancellationToken cancellationToken = default)
    {
        var script = await VisibleScriptAsync(scriptId, cancellationToken);
        if (script == null) return null;
        var schedule = await _db.LuaScriptSchedules.AsNoTracking().FirstOrDefaultAsync(s => s.ScriptId == scriptId, cancellationToken);
        return ToDto(script, schedule, await DefaultTimeZoneForAsync(script.OrganizationId, cancellationToken));
    }

    /// <summary>Every visible script whose trigger is Scheduled or that has a schedule, soonest next run first.</summary>
    public async Task<IReadOnlyList<LuaScheduleDto>> ListAsync(CancellationToken cancellationToken = default)
    {
        var schedules = await _db.LuaScriptSchedules.AsNoTracking().ToListAsync(cancellationToken);
        var scheduledIds = schedules.Select(s => s.ScriptId).ToList();
        var scripts = await _db.LuaScripts.AsNoTracking()
            .Where(s => s.TriggerType == LuaScriptTriggerType.Scheduled || scheduledIds.Contains(s.Id))
            .ToListAsync(cancellationToken);
        var byScript = schedules.ToDictionary(s => s.ScriptId);
        var organizationIds = scripts.Select(s => s.OrganizationId).Where(o => !string.IsNullOrWhiteSpace(o)).Distinct().ToList();
        var zones = await _db.OrganizationSettings.AsNoTracking()
            .Where(o => organizationIds.Contains(o.OrganizationId))
            .ToDictionaryAsync(o => o.OrganizationId, o => o.TimeZone, cancellationToken);
        string DefaultFor(string? organizationId) =>
            (organizationId != null ? OrganizationTimeZones.Normalize(zones.GetValueOrDefault(organizationId)) : null) ?? DefaultTimeZone;
        return scripts
            .Select(s => ToDto(s, byScript.GetValueOrDefault(s.Id), DefaultFor(s.OrganizationId)))
            .OrderBy(d => d.NextRunAt == null || !d.Enabled || !d.ScriptActive || !d.ScriptScheduled)
            .ThenBy(d => d.NextRunAt)
            .ThenBy(d => d.ScriptName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Saves the schedule; null when the script is not visible. Throws <see cref="LuaScheduleValidationException"/> or <see cref="TenantWriteDeniedException"/>.</summary>
    /// <param name="userId">
    /// The caller's account id: scheduled runs execute as the last editor of the schedule (when that is a real
    /// account; otherwise the schedule keeps its run-as user, or the script's).
    /// </param>
    public async Task<LuaScheduleDto?> UpsertAsync(Guid scriptId, UpsertLuaScheduleRequestDto request, string? user, CancellationToken cancellationToken = default, string? userId = null)
    {
        var script = await VisibleScriptAsync(scriptId, cancellationToken);
        if (script == null) return null;
        TenantWriteScope.EnsureMayChange(_db, script.OrganizationId);

        var now = _clock.GetUtcNow();
        var defaultZone = await DefaultTimeZoneForAsync(script.OrganizationId, cancellationToken);
        var definition = ToDefinition(request, defaultZone);
        var zone = LuaScheduleCalculator.Validate(definition, _options, now);
        var timeout = request.TimeoutSeconds ?? _options.DefaultTimeoutSeconds;
        if (timeout < 1 || timeout > _options.MaxTimeoutSeconds)
        {
            throw new LuaScheduleValidationException($"The run timeout must be between 1 and {_options.MaxTimeoutSeconds} seconds.");
        }
        var stations = CleanTargets(request.TargetStationIds, "station");
        var groups = CleanTargets(request.TargetMachineGroupIds, "machine group");

        var schedule = await _db.LuaScriptSchedules.FirstOrDefaultAsync(s => s.ScriptId == scriptId, cancellationToken);
        if (schedule == null)
        {
            schedule = new LuaScriptSchedule { ScriptId = scriptId, CreatedAt = now };
            _db.LuaScriptSchedules.Add(schedule);
        }
        schedule.OrganizationId = script.OrganizationId;
        if (!string.IsNullOrWhiteSpace(userId))
        {
            var editor = await _db.AuthUsers.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.Id, u.Name, u.Email }).FirstOrDefaultAsync(cancellationToken);
            if (editor != null)
            {
                schedule.RunAsUserId = editor.Id;
                schedule.RunAsUserName = string.IsNullOrWhiteSpace(editor.Name) ? editor.Email : editor.Name;
            }
        }
        schedule.Kind = definition.Kind;
        schedule.CronExpression = definition.Kind == LuaScheduleKind.Cron ? definition.CronExpression!.Trim() : null;
        schedule.IntervalSeconds = definition.Kind == LuaScheduleKind.Interval ? definition.IntervalSeconds : null;
        schedule.TimeZoneId = definition.TimeZoneId;
        schedule.StartsAt = definition.StartsAt;
        schedule.EndsAt = definition.EndsAt;
        schedule.Enabled = request.Enabled;
        schedule.MissedRunPolicy = request.MissedRunPolicy;
        schedule.TimeoutSeconds = timeout;
        schedule.TargetStationIds = stations;
        schedule.TargetMachineGroupIds = groups;
        // An edit starts from now: occurrences before the edit are not "missed".
        schedule.NextRunAt = LuaScheduleCalculator.NextAfter(definition, zone, now);
        schedule.UpdatedAt = now;
        schedule.UpdatedBy = user;
        schedule.Version = Guid.NewGuid();
        await SaveAsync(cancellationToken);
        return ToDto(script, schedule, await DefaultTimeZoneForAsync(script.OrganizationId, cancellationToken));
    }

    /// <summary>Pauses or resumes; resuming continues from now (occurrences during the pause are not caught up).</summary>
    public async Task<LuaScheduleDto?> SetEnabledAsync(Guid scriptId, bool enabled, string? user, CancellationToken cancellationToken = default)
    {
        var script = await VisibleScriptAsync(scriptId, cancellationToken);
        if (script == null) return null;
        var schedule = await _db.LuaScriptSchedules.FirstOrDefaultAsync(s => s.ScriptId == scriptId, cancellationToken);
        if (schedule == null) return null;
        TenantWriteScope.EnsureMayChange(_db, script.OrganizationId);

        var now = _clock.GetUtcNow();
        if (enabled && !schedule.Enabled)
        {
            var definition = LuaScheduleDefinition.From(schedule);
            var zone = LuaScheduleCalculator.Validate(definition, _options, now, requireUpcoming: false);
            schedule.NextRunAt = LuaScheduleCalculator.NextAfter(definition, zone, now);
        }
        schedule.Enabled = enabled;
        schedule.UpdatedAt = now;
        schedule.UpdatedBy = user;
        schedule.Version = Guid.NewGuid();
        await SaveAsync(cancellationToken);
        return ToDto(script, schedule, await DefaultTimeZoneForAsync(script.OrganizationId, cancellationToken));
    }

    /// <summary>Removes the schedule (the run history stays); null when the script is not visible, false when it had none.</summary>
    public async Task<bool?> DeleteAsync(Guid scriptId, CancellationToken cancellationToken = default)
    {
        var script = await VisibleScriptAsync(scriptId, cancellationToken);
        if (script == null) return null;
        var schedule = await _db.LuaScriptSchedules.FirstOrDefaultAsync(s => s.ScriptId == scriptId, cancellationToken);
        if (schedule == null) return false;
        TenantWriteScope.EnsureMayChange(_db, script.OrganizationId);
        _db.LuaScriptSchedules.Remove(schedule);
        await SaveAsync(cancellationToken);
        return true;
    }

    /// <summary>The next runs of a definition (validation errors as <see cref="LuaScheduleValidationException"/>).</summary>
    /// <remarks>
    /// Without a zone the preview uses the zone of <paramref name="organizationId"/> (the script's organisation,
    /// or the caller's active one), like saving would.
    /// </remarks>
    public async Task<LuaSchedulePreviewDto> PreviewAsync(LuaSchedulePreviewRequestDto request, string? organizationId = null, CancellationToken cancellationToken = default)
    {
        var count = request.Count ?? 5;
        if (count < 1 || count > MaxPreviewCount)
        {
            throw new LuaScheduleValidationException($"Count must be between 1 and {MaxPreviewCount}.");
        }
        var now = _clock.GetUtcNow();
        var definition = ToDefinition(request, await DefaultTimeZoneForAsync(organizationId ?? _db.CurrentOrganizationId, cancellationToken));
        var zone = LuaScheduleCalculator.Validate(definition, _options, now, requireUpcoming: false);
        return new LuaSchedulePreviewDto
        {
            TimeZone = definition.TimeZoneId,
            NextRuns = LuaScheduleCalculator.Upcoming(definition, zone, now, count)
        };
    }

    /// <summary>A page of the script's runs, newest first; null when the script is not visible.</summary>
    public async Task<LuaScriptRunPageDto?> ListRunsAsync(Guid scriptId, int page, int pageSize, CancellationToken cancellationToken = default)
    {
        var script = await VisibleScriptAsync(scriptId, cancellationToken);
        if (script == null) return null;
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var query = _db.LuaScriptRuns.AsNoTracking().Where(r => r.ScriptId == scriptId);
        var total = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .ToListAsync(cancellationToken);
        return new LuaScriptRunPageDto
        {
            Items = items.Select(r => LuaScriptRunDto.From(r, script.Name)).ToList(),
            Total = total,
            Page = page,
            PageSize = pageSize
        };
    }

    /// <summary>Runs the script now in its owner's scope; null when it is not visible.</summary>
    public async Task<LuaScriptRunDto?> RunNowAsync(Guid scriptId, string? user, CancellationToken cancellationToken = default)
    {
        var script = await VisibleScriptAsync(scriptId, cancellationToken);
        if (script == null) return null;
        return await _runner.RunNowAsync(scriptId, user, cancellationToken);
    }

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new LuaScheduleConflictException("The schedule changed meanwhile (a run started or finished); reload and try again.");
        }
    }

    private static LuaScheduleDefinition ToDefinition(LuaScheduleDefinitionDto dto, string defaultTimeZone) => new(
        dto.Kind,
        dto.CronExpression,
        dto.IntervalSeconds,
        string.IsNullOrWhiteSpace(dto.TimeZone) ? defaultTimeZone : dto.TimeZone.Trim(),
        dto.StartsAt,
        dto.EndsAt);

    private static List<string> CleanTargets(List<string>? ids, string what)
    {
        var clean = (ids ?? new List<string>())
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (clean.Count > MaxTargets) throw new LuaScheduleValidationException($"At most {MaxTargets} {what} targets are allowed.");
        if (clean.Any(id => id.Length > 128)) throw new LuaScheduleValidationException($"A {what} id is longer than 128 characters.");
        return clean;
    }

    private LuaScheduleDto ToDto(LuaScriptRecord script, LuaScriptSchedule? schedule, string defaultTimeZone)
    {
        var now = _clock.GetUtcNow();
        return new LuaScheduleDto
        {
            ScriptId = script.Id,
            ScriptName = script.Name,
            OrganizationId = script.OrganizationId,
            ScriptScheduled = script.TriggerType == LuaScriptTriggerType.Scheduled,
            ScriptActive = script.IsActive,
            Configured = schedule != null,
            Kind = schedule?.Kind ?? LuaScheduleKind.Cron,
            CronExpression = schedule == null ? "0 * * * *" : schedule.CronExpression,
            IntervalSeconds = schedule?.IntervalSeconds,
            RunAsUserId = schedule?.RunAsUserId ?? script.RunAsUserId,
            RunAsUserName = schedule?.RunAsUserId != null ? schedule.RunAsUserName : script.RunAsUserName,
            TimeZone = schedule?.TimeZoneId ?? defaultTimeZone,
            DefaultTimeZone = defaultTimeZone,
            StartsAt = schedule?.StartsAt,
            EndsAt = schedule?.EndsAt,
            Enabled = schedule?.Enabled ?? true,
            MissedRunPolicy = schedule?.MissedRunPolicy ?? LuaMissedRunPolicy.Skip,
            TimeoutSeconds = schedule?.TimeoutSeconds ?? _options.DefaultTimeoutSeconds,
            MaxTimeoutSeconds = _options.MaxTimeoutSeconds,
            TargetStationIds = schedule?.TargetStationIds ?? new List<string>(),
            TargetMachineGroupIds = schedule?.TargetMachineGroupIds ?? new List<string>(),
            NextRunAt = schedule?.NextRunAt,
            LastRunAt = schedule?.LastRunAt,
            LastRunStatus = schedule?.LastRunStatus,
            Running = schedule?.LeaseExpiresAt is { } leaseEnd && leaseEnd > now,
            UpdatedAt = schedule?.UpdatedAt,
            UpdatedBy = schedule?.UpdatedBy
        };
    }
}
