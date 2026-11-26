namespace Heimdall.Infrastructure.Services.Escalations;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Time;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Escalation matrix and ticket escalations: the versioned matrix per organization (own versions, else the platform
/// default, else <see cref="EscalationMatrixDefaults"/>), target resolution to people (dedications, personnel groups,
/// users, roles, external contacts), manual escalation onto a level, the matrix step the runner applies to a ticket,
/// and the read models of the ticket page and the overview.
///
/// The clock of the matrix is the time since the ticket was created. A level is reached when its threshold passed
/// and the ticket is not resolved (and, with <see cref="EscalationMatrixDefinition.SuspendWhilePending"/>, not
/// Pending). <see cref="MaintenanceTicket.EscalationLevel"/> holds the highest level reached and only goes up, so a
/// round is idempotent: it raises a ticket only to a level above the one it already has.
/// </summary>
public sealed class TicketEscalationService
{
    public const string PlatformKey = "";
    private const int MaxRecipients = 25;

    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;

    public TicketEscalationService(AppDbContext db, TimeProvider? clock = null)
    {
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    public static string KeyOf(string? organizationId) => string.IsNullOrWhiteSpace(organizationId) ? PlatformKey : organizationId;

    // ------------------------------------------------------------------ matrix

    /// <summary>The matrix in force for <paramref name="organizationKey"/> and its origin.</summary>
    public async Task<EscalationMatrixDocument> GetMatrixAsync(string organizationKey, CancellationToken cancellationToken = default)
    {
        var own = await LatestAsync(organizationKey, cancellationToken);
        var lease = await _db.EscalationRunnerLeases.AsNoTracking().FirstOrDefaultAsync(l => l.Name == EscalationRunnerLease.EscalationRunnerName, cancellationToken);
        if (own != null)
        {
            return new EscalationMatrixDocument
            {
                OrganizationKey = organizationKey,
                Version = own.Version,
                OwnVersion = own.Version,
                UpdatedAt = own.CreatedAt,
                UpdatedBy = own.CreatedBy,
                ChangeNote = own.ChangeNote,
                Definition = Parse(own.DefinitionJson),
                RunnerLastRunAt = lease?.LastRunAt
            };
        }

        var platform = organizationKey == PlatformKey ? null : await LatestAsync(PlatformKey, cancellationToken);
        return new EscalationMatrixDocument
        {
            OrganizationKey = organizationKey,
            Version = platform?.Version ?? 0,
            OwnVersion = 0,
            Inherited = true,
            InheritedFrom = platform != null ? "platform" : "built-in",
            UpdatedAt = platform?.CreatedAt,
            UpdatedBy = platform?.CreatedBy,
            ChangeNote = platform?.ChangeNote,
            Definition = platform != null ? Parse(platform.DefinitionJson) : EscalationMatrixDefaults.Create(),
            RunnerLastRunAt = lease?.LastRunAt
        };
    }

    /// <summary>The matrix and version that apply to tickets of <paramref name="organizationId"/>.</summary>
    public async Task<(EscalationMatrixDefinition Matrix, int Version)> MatrixForAsync(string? organizationId, CancellationToken cancellationToken = default)
    {
        var document = await GetMatrixAsync(KeyOf(organizationId), cancellationToken);
        return (document.Definition, document.Version);
    }

    public async Task<List<EscalationMatrixVersionSummary>> ListVersionsAsync(string organizationKey, CancellationToken cancellationToken = default)
    {
        var versions = await _db.EscalationMatrixVersions.AsNoTracking()
            .Where(v => v.OrganizationKey == organizationKey)
            .OrderByDescending(v => v.Version)
            .Take(200)
            .Select(v => new EscalationMatrixVersionSummary
            {
                Version = v.Version,
                CreatedAt = v.CreatedAt,
                CreatedBy = v.CreatedBy,
                ChangeNote = v.ChangeNote,
                RestoredFromVersion = v.RestoredFromVersion
            })
            .ToListAsync(cancellationToken);
        if (versions.Count > 0) versions[0].Current = true;
        return versions;
    }

    public async Task<EscalationMatrixVersionDetail?> GetVersionAsync(string organizationKey, int version, CancellationToken cancellationToken = default)
    {
        if (version == 0)
        {
            return new EscalationMatrixVersionDetail { Version = 0, ChangeNote = "Built-in default", Definition = EscalationMatrixDefaults.Create() };
        }
        var row = await _db.EscalationMatrixVersions.AsNoTracking()
            .FirstOrDefaultAsync(v => v.OrganizationKey == organizationKey && v.Version == version, cancellationToken);
        return row == null ? null : new EscalationMatrixVersionDetail
        {
            Version = row.Version,
            CreatedAt = row.CreatedAt,
            CreatedBy = row.CreatedBy,
            ChangeNote = row.ChangeNote,
            RestoredFromVersion = row.RestoredFromVersion,
            Definition = Parse(row.DefinitionJson)
        };
    }

    /// <summary>Structural rules plus the groups and users the cells name (they must exist for the organization).</summary>
    public async Task<EscalationMatrixValidation> ValidateAsync(EscalationMatrixDefinition? definition, string organizationKey, CancellationToken cancellationToken = default)
    {
        var structural = EscalationMatrixValidator.Validate(definition?.Normalize());
        if (definition == null) return structural;
        var errors = structural.Errors.ToList();

        var cells = definition.Rows.SelectMany(r => r.Cells.Where(c => c.Enabled).Select(c => (Row: r, Cell: c))).ToList();
        var groupIds = cells.Where(x => x.Cell.Target?.Kind == EscalationTargetKinds.PersonnelGroup)
            .Select(x => x.Cell.Target.Value).Where(v => Guid.TryParse(v, out _)).Select(v => Guid.Parse(v!)).Distinct().ToList();
        var known = await _db.PersonnelGroups.IgnoreQueryFilters().AsNoTracking()
            .Where(g => groupIds.Contains(g.Id) && (g.OrganizationId == null || organizationKey == PlatformKey || g.OrganizationId == organizationKey))
            .Select(g => g.Id).ToListAsync(cancellationToken);
        // A user cell without a value is a structural error (reported above), not something to look up.
        var userIds = cells.Where(x => x.Cell.Target?.Kind == EscalationTargetKinds.User && !string.IsNullOrWhiteSpace(x.Cell.Target.Value))
            .Select(x => x.Cell.Target.Value!.Trim()).Distinct().ToList();
        var knownUsers = userIds.Count == 0 ? new List<string>() : await _db.AuthUsers.AsNoTracking()
            .Where(u => userIds.Contains(u.Id)).Select(u => u.Id).ToListAsync(cancellationToken);

        foreach (var (row, cell) in cells)
        {
            var level = definition.LevelNumber(cell.LevelId);
            var where = $"{EscalationRowKeys.Label(row.Key)} L{level}";
            var path = $"rows.{row.Key}.cells.{cell.LevelId}.target.value";
            if (cell.Target?.Kind == EscalationTargetKinds.PersonnelGroup && !string.IsNullOrWhiteSpace(cell.Target.Value)
                && (!Guid.TryParse(cell.Target.Value, out var gid) || !known.Contains(gid)))
                errors.Add(new EscalationMatrixIssue(path, $"{where}: the personnel group no longer exists.", row.Key, cell.LevelId));
            if (cell.Target?.Kind == EscalationTargetKinds.User && !string.IsNullOrWhiteSpace(cell.Target.Value) && !knownUsers.Contains(cell.Target.Value.Trim()))
                errors.Add(new EscalationMatrixIssue(path, $"{where}: the user does not exist.", row.Key, cell.LevelId));
        }
        return new EscalationMatrixValidation(errors, structural.Warnings);
    }

    /// <summary>
    /// Saves <paramref name="definition"/> as the next version of <paramref name="organizationKey"/>.
    /// <paramref name="expectedVersion"/> is the own version the editor loaded (0 when it showed an inherited matrix).
    /// </summary>
    public async Task<EscalationMatrixDocument> SaveAsync(string organizationKey, EscalationMatrixDefinition definition, int expectedVersion,
        string? changeNote, string actor, int? restoredFrom = null, CancellationToken cancellationToken = default)
    {
        definition.Normalize();
        var validation = await ValidateAsync(definition, organizationKey, cancellationToken);
        if (!validation.IsValid) throw new EscalationMatrixValidationException(validation);

        var note = string.IsNullOrWhiteSpace(changeNote) ? null : changeNote.Trim();
        if (note is { Length: > EscalationMatrixRules.MaxChangeNoteLength }) note = note[..EscalationMatrixRules.MaxChangeNoteLength];

        var current = await LatestAsync(organizationKey, cancellationToken);
        var currentVersion = current?.Version ?? 0;
        if (currentVersion != expectedVersion) throw new EscalationMatrixConflictException(currentVersion);

        var row = new EscalationMatrixVersion
        {
            OrganizationKey = organizationKey,
            Version = currentVersion + 1,
            DefinitionJson = EscalationMatrixJson.Serialize(definition),
            ChangeNote = note,
            RestoredFromVersion = restoredFrom,
            CreatedBy = actor,
            CreatedAt = _clock.GetUtcNow()
        };
        _db.EscalationMatrixVersions.Add(row);
        _db.AuditLogs.Add(new AuditLog
        {
            UserId = actor,
            UserName = actor,
            Action = restoredFrom != null ? "RESTORE" : "CONFIG_CHANGE",
            EntityType = "EscalationMatrix",
            EntityId = $"{(organizationKey == PlatformKey ? "platform" : organizationKey)}:v{row.Version}",
            OldValuesJson = current?.DefinitionJson,
            NewValuesJson = row.DefinitionJson,
            OrganizationId = organizationKey == PlatformKey ? null : organizationKey,
            Timestamp = row.CreatedAt
        });
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Unique (organization, version): another save took this version first.
            _db.ChangeTracker.Clear();
            throw new EscalationMatrixConflictException((await LatestAsync(organizationKey, cancellationToken))?.Version ?? currentVersion);
        }
        return await GetMatrixAsync(organizationKey, cancellationToken);
    }

    /// <summary>Saves a copy of <paramref name="version"/> as the next version (0 restores the built-in default).</summary>
    public async Task<EscalationMatrixDocument?> RestoreAsync(string organizationKey, int version, int expectedVersion, string? changeNote, string actor, CancellationToken cancellationToken = default)
    {
        var source = await GetVersionAsync(organizationKey, version, cancellationToken);
        if (source == null) return null;
        var note = string.IsNullOrWhiteSpace(changeNote) ? $"Restored version {version}" : changeNote;
        return await SaveAsync(organizationKey, source.Definition, expectedVersion, note, actor, version, cancellationToken);
    }

    private Task<EscalationMatrixVersion?> LatestAsync(string organizationKey, CancellationToken cancellationToken) =>
        _db.EscalationMatrixVersions.AsNoTracking()
            .Where(v => v.OrganizationKey == organizationKey)
            .OrderByDescending(v => v.Version)
            .FirstOrDefaultAsync(cancellationToken);

    private static EscalationMatrixDefinition Parse(string json) =>
        (EscalationMatrixJson.Deserialize(json) ?? EscalationMatrixDefaults.Create()).Normalize();

    // ------------------------------------------------------------------ targets

    /// <summary>The label and the people a target resolves to for <paramref name="ticket"/>.</summary>
    public async Task<(string Label, List<EscalationRecipient> Recipients)> ResolveTargetAsync(MaintenanceTicket ticket, EscalationTargetDefinition? target, CancellationToken cancellationToken = default)
    {
        target ??= new EscalationTargetDefinition();
        var value = target.Value?.Trim();
        // Whose people a target resolves to (review r9 C-6): the ticket's organisation; for a ticket without one, the
        // caller's (a tenant scope, the sentinel = nobody); only the platform scope resolves across organisations.
        var organization = ticket.OrganizationId ?? _db.CurrentOrganizationId;
        try
        {
            switch (target.Kind)
            {
                case EscalationTargetKinds.DedicatedEngineer:
                    {
                        if (ticket.MachineId is not { } machineId) return ("Responsible engineer (no station on the ticket)", new());
                        var resolved = await new DelegationRecipeService(_db).ResolvePersonnelForMachineAsync(machineId, cancellationToken: cancellationToken);
                        if (!string.IsNullOrWhiteSpace(resolved.EffectiveAssigneeName) || !string.IsNullOrWhiteSpace(resolved.EffectiveAssigneeId))
                        {
                            var name = resolved.EffectiveAssigneeName ?? resolved.EffectiveAssigneeId!;
                            return ($"Responsible engineer: {name}", new() { new EscalationRecipient(resolved.EffectiveAssigneeId ?? name, name) });
                        }
                        if (resolved.EffectiveGroupId is { } groupId)
                        {
                            var (_, members) = await GroupAsync(groupId, organization, cancellationToken);
                            return ($"Responsible team: {resolved.EffectiveGroupName ?? "group"}", members);
                        }
                        return ("Responsible engineer (no dedication for the station)", new());
                    }
                case EscalationTargetKinds.PersonnelGroup when Guid.TryParse(value, out var gid):
                    {
                        var (name, members) = await GroupAsync(gid, organization, cancellationToken);
                        return (name ?? TicketEscalationState.TargetLabelOf(target), members);
                    }
                case EscalationTargetKinds.User when !string.IsNullOrEmpty(value):
                    {
                        var users = _db.AuthUsers.AsNoTracking().Where(u => u.Id == value);
                        if (organization != null) users = users.Where(u => _db.AuthMembers.Any(m => m.UserId == u.Id && m.OrganizationId == organization));
                        var user = await users.Select(u => new { u.Id, u.Name }).FirstOrDefaultAsync(cancellationToken);
                        return user == null
                            ? (TicketEscalationState.TargetLabelOf(target), new())
                            : (user.Name, new() { new EscalationRecipient(user.Id, user.Name) });
                    }
                case EscalationTargetKinds.Role when !string.IsNullOrEmpty(value):
                    {
                        var people = await RoleHoldersAsync(value, organization, cancellationToken);
                        return (TicketEscalationState.TargetLabelOf(target), people);
                    }
                case EscalationTargetKinds.External:
                    return (TicketEscalationState.TargetLabelOf(target), new());
            }
        }
        catch (InvalidOperationException)
        {
            // Resolution is best effort (a provider that cannot run a query); the label still names the target.
        }
        return (TicketEscalationState.TargetLabelOf(target), new());
    }

    /// <summary>
    /// A personnel group's name and members: a global group or one of <paramref name="organizationId"/> (any group in
    /// the platform scope, when <paramref name="organizationId"/> is null). Read without the context's tenant filter (the
    /// matrix runner is unscoped), so the organisation is checked here.
    /// </summary>
    private async Task<(string? Name, List<EscalationRecipient> Members)> GroupAsync(Guid groupId, string? organizationId, CancellationToken cancellationToken)
    {
        var group = await _db.PersonnelGroups.IgnoreQueryFilters().AsNoTracking().Include(g => g.Members)
            .FirstOrDefaultAsync(g => g.Id == groupId && (organizationId == null || g.OrganizationId == null || g.OrganizationId == organizationId), cancellationToken);
        if (group == null) return (null, new());
        return (group.Name, group.Members.Take(MaxRecipients).Select(m => new EscalationRecipient(m.UserId, m.UserName ?? m.UserId)).ToList());
    }

    private async Task<List<EscalationRecipient>> RoleHoldersAsync(string role, string? organizationId, CancellationToken cancellationToken)
    {
        var query = _db.AuthUsers.AsNoTracking().Where(u => u.Role != null && u.Role.Contains(role));
        if (!string.IsNullOrWhiteSpace(organizationId))
        {
            var members = _db.AuthMembers.AsNoTracking().Where(m => m.OrganizationId == organizationId).Select(m => m.UserId);
            query = query.Where(u => members.Contains(u.Id));
        }
        var candidates = await query.OrderBy(u => u.Name).Take(200).Select(u => new { u.Id, u.Name, u.Role }).ToListAsync(cancellationToken);
        return candidates
            .Where(u => (u.Role ?? string.Empty).Split(',').Any(r => string.Equals(r.Trim(), role, StringComparison.OrdinalIgnoreCase)))
            .Take(MaxRecipients)
            .Select(u => new EscalationRecipient(u.Id, u.Name))
            .ToList();
    }

    // ------------------------------------------------------------------ escalating

    /// <summary>
    /// Raises <paramref name="ticket"/> (tracked) to <paramref name="level"/> and adds the history event; the caller
    /// saves. <paramref name="targetOverride"/> replaces the matrix cell's target.
    /// </summary>
    public async Task<TicketEscalationEvent> ApplyLevelAsync(MaintenanceTicket ticket, EscalationMatrixDefinition matrix, int matrixVersion, int level,
        string source, string actor, string? reason, EscalationHandoverState? handover = null, EscalationTargetDefinition? targetOverride = null,
        int? thresholdMinutes = null, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var rowKey = EscalationMatrixEvaluator.RowKeyFor(matrix, ticket.Priority, ticket.IsLineStop);
        var row = matrix.Row(rowKey);
        var cell = row == null ? null : matrix.Cell(row, level);
        var target = targetOverride ?? cell?.Target ?? new EscalationTargetDefinition();
        var (label, recipients) = await ResolveTargetAsync(ticket, target, cancellationToken);
        var mode = handover is { } h && h != EscalationHandoverState.None ? h : EscalationMatrixRules.ParseHandover(cell?.Handover);
        var levelName = matrix.Level(level)?.Name ?? $"L{level}";

        if (!ticket.IsEscalated)
        {
            ticket.EscalatedAt = now;
        }
        ticket.IsEscalated = true;
        ticket.EscalationLevel = level;
        ticket.EscalationLevelReachedAt = now;
        ticket.EscalatedBy = Truncate(actor, 255);
        ticket.EscalationReason = string.IsNullOrWhiteSpace(reason) ? $"Escalated to L{level} {levelName}" : reason;
        ticket.EscalationTarget = Truncate(label, 128);
        ticket.EscalationHandoverState = mode;
        ticket.EscalationClosedAt = null;
        ticket.EscalationClosedBy = null;
        // A level reached (a higher one, or the same again after a close) needs a new acknowledgement.
        TicketEscalationAcknowledgement.Clear(ticket);

        var entry = new TicketEscalationEvent
        {
            TicketId = ticket.Id,
            OrganizationId = ticket.OrganizationId,
            Action = TicketEscalationActions.Escalated,
            Source = source,
            Level = level,
            LevelName = Truncate(levelName, 64),
            RowKey = rowKey,
            ThresholdMinutes = thresholdMinutes,
            TargetKind = target.Kind,
            TargetValue = Truncate(target.Value, 255),
            TargetLabel = Truncate(label, 255),
            RecipientsJson = TicketEscalationState.SerializeRecipients(recipients),
            Handover = mode,
            Reason = Truncate(ticket.EscalationReason, 1000),
            Actor = Truncate(actor, 255),
            MatrixVersion = matrixVersion,
            OccurredAt = now
        };
        _db.TicketEscalationEvents.Add(entry);
        return entry;
    }

    /// <summary>
    /// A person (or a script) escalates <paramref name="ticketId"/>. Without a <paramref name="level"/> the ticket goes
    /// one level up (or, for the legacy target keywords DedicatedEngineer / Management, to the first level escalating
    /// to that kind of target); a free-text <paramref name="legacyTarget"/> becomes an external target. Null when the
    /// ticket is not visible.
    /// </summary>
    public async Task<MaintenanceTicket?> EscalateAsync(Guid ticketId, int? level, string? reason, string actor, EscalationHandoverState? handover = null,
        EscalationTargetDefinition? targetOverride = null, string? legacyTarget = null, string source = TicketEscalationSources.Manual,
        CancellationToken cancellationToken = default)
    {
        var ticket = await _db.MaintenanceTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_db, ticket.OrganizationId);
        var (matrix, version) = await MatrixForAsync(ticket.OrganizationId, cancellationToken);
        var rowKey = EscalationMatrixEvaluator.RowKeyFor(matrix, ticket.Priority, ticket.IsLineStop);
        var target = targetOverride ?? LegacyTargetOverride(legacyTarget);
        var chosen = level is { } l
            ? Math.Clamp(l, 1, Math.Max(1, matrix.Levels.Count))
            : EscalationMatrixEvaluator.DefaultManualLevel(matrix, rowKey, ticket.EscalationLevel, legacyTarget);
        await ApplyLevelAsync(ticket, matrix, version, chosen, source, actor, reason, handover, target, cancellationToken: cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return ticket;
    }

    /// <summary>A free-text legacy target (not one of the old keywords) as an external target; null otherwise.</summary>
    public static EscalationTargetDefinition? LegacyTargetOverride(string? legacyTarget)
    {
        if (string.IsNullOrWhiteSpace(legacyTarget)) return null;
        var value = legacyTarget.Trim();
        if (value.Equals("DedicatedEngineer", StringComparison.OrdinalIgnoreCase) || value.Equals("Management", StringComparison.OrdinalIgnoreCase)) return null;
        return new EscalationTargetDefinition { Kind = EscalationTargetKinds.External, Value = Truncate(value, 255), Label = Truncate(value, 255) };
    }

    /// <summary>Closes the escalation of an open ticket (the level stays); null when the ticket is not visible.</summary>
    public async Task<MaintenanceTicket?> DeescalateAsync(Guid ticketId, string actor, string? notes, CancellationToken cancellationToken = default)
    {
        var ticket = await _db.MaintenanceTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_db, ticket.OrganizationId);
        if (ticket.IsEscalated)
        {
            CloseEscalation(ticket, TicketEscalationActions.Deescalated, TicketEscalationSources.Manual, actor, notes);
        }
        else
        {
            ticket.EscalationClosedAt ??= _clock.GetUtcNow();
            ticket.EscalationClosedBy ??= actor;
        }
        await _db.SaveChangesAsync(cancellationToken);
        return ticket;
    }

    /// <summary>
    /// A person acknowledges the current escalation level of <paramref name="ticketId"/> (<see cref="TicketEscalationAcknowledgement"/>).
    /// Idempotent: an acknowledged level stays with its first acknowledgement. Refused on a closed ticket and on one
    /// without an active escalation; organisation-less tickets are read-only for tenants (<see cref="Heimdall.Shared.Data.TenantWriteDeniedException"/>).
    /// </summary>
    public async Task<EscalationAcknowledgementResult> AcknowledgeAsync(Guid ticketId, string actor, CancellationToken cancellationToken = default)
    {
        var ticket = await _db.MaintenanceTickets.FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null) return new EscalationAcknowledgementResult(null, EscalationAcknowledgementOutcome.NotFound);
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_db, ticket.OrganizationId);
        if (Heimdall.Infrastructure.Repositories.TicketClosureGate.IsClosed(ticket.Status))
            return new EscalationAcknowledgementResult(ticket, EscalationAcknowledgementOutcome.TicketClosed);
        if (!TicketEscalationAcknowledgement.CanAcknowledge(ticket))
            return new EscalationAcknowledgementResult(ticket, EscalationAcknowledgementOutcome.NotEscalated);
        if (!TicketEscalationAcknowledgement.Apply(ticket, actor, _clock.GetUtcNow()))
            return new EscalationAcknowledgementResult(ticket, EscalationAcknowledgementOutcome.AlreadyAcknowledged);
        await _db.SaveChangesAsync(cancellationToken);
        return new EscalationAcknowledgementResult(ticket, EscalationAcknowledgementOutcome.Acknowledged);
    }

    /// <summary>Ends an active escalation (tracked ticket) and records why; the caller saves.</summary>
    public TicketEscalationEvent CloseEscalation(MaintenanceTicket ticket, string action, string source, string actor, string? reason)
    {
        var now = _clock.GetUtcNow();
        ticket.IsEscalated = false;
        ticket.EscalationClosedAt = now;
        ticket.EscalationClosedBy = Truncate(actor, 255);
        var entry = new TicketEscalationEvent
        {
            TicketId = ticket.Id,
            OrganizationId = ticket.OrganizationId,
            Action = action,
            Source = source,
            Level = ticket.EscalationLevel,
            TargetLabel = Truncate(ticket.EscalationTarget, 255),
            Handover = ticket.EscalationHandoverState == EscalationHandoverState.None ? EscalationHandoverState.Notification : ticket.EscalationHandoverState,
            Reason = Truncate(reason ?? (action == TicketEscalationActions.Closed ? $"Ticket {ticket.Status.ToLowerInvariant()}" : "De-escalated"), 1000),
            Actor = Truncate(actor, 255),
            OccurredAt = now
        };
        _db.TicketEscalationEvents.Add(entry);
        return entry;
    }

    /// <summary>
    /// A ticket that arrives escalated (the collision rule, a client that sends <c>isEscalated</c>): put it on a level
    /// before it is first saved. Rule escalations (actor <c>System:...</c>) to the dedicated engineer land on the first
    /// level escalating to the dedicated engineer; others one level up.
    /// </summary>
    public async Task ApplyInitialEscalationAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        if (!ticket.IsEscalated) return;
        var (matrix, version) = await MatrixForAsync(ticket.OrganizationId, cancellationToken);
        var rowKey = EscalationMatrixEvaluator.RowKeyFor(matrix, ticket.Priority, ticket.IsLineStop);
        var level = EscalationMatrixEvaluator.DefaultManualLevel(matrix, rowKey, 0, ticket.EscalationTarget);
        var actor = string.IsNullOrWhiteSpace(ticket.EscalatedBy) ? "System" : ticket.EscalatedBy!;
        var source = actor.StartsWith("System:", StringComparison.OrdinalIgnoreCase) ? TicketEscalationSources.Rule : TicketEscalationSources.Manual;
        var handover = ticket.EscalationHandoverState == EscalationHandoverState.None ? (EscalationHandoverState?)null : ticket.EscalationHandoverState;
        var reason = ticket.EscalationReason;
        var target = LegacyTargetOverride(ticket.EscalationTarget);
        ticket.IsEscalated = false; // ApplyLevel starts the escalation (EscalatedAt) itself
        await ApplyLevelAsync(ticket, matrix, version, level, source, actor, reason, handover, target, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// One matrix step for a tracked ticket (the runner): closes the escalation of a resolved ticket, or raises an open
    /// one to the highest due level above its current one that the matrix has not announced for it yet. Returns what
    /// happened (null = nothing); the caller saves.
    /// </summary>
    /// <param name="announcedLevels">
    /// Levels the matrix already raised this ticket to (<see cref="MatrixAnnouncedLevelsAsync"/>); null = read them here.
    /// A ticket can sit below such a level after a manual escalation to a lower one: the matrix does not announce a
    /// level twice (unique index <c>ux_ticket_escalation_events_matrix_level</c>), it moves on to the next due level.
    /// </param>
    public async Task<string?> ApplyMatrixAsync(MaintenanceTicket ticket, EscalationMatrixDefinition matrix, int matrixVersion,
        CancellationToken cancellationToken = default, IReadOnlySet<int>? announcedLevels = null)
    {
        if (TicketEscalationState.IsResolvedStatus(ticket.Status))
        {
            if (!ticket.IsEscalated) return null;
            CloseEscalation(ticket, TicketEscalationActions.Closed, TicketEscalationSources.Matrix, TicketEscalationSources.MatrixActor, null);
            return TicketEscalationActions.Closed;
        }
        if (matrix.SuspendWhilePending && TicketEscalationState.IsPendingStatus(ticket.Status)) return null;

        var ladder = EscalationMatrixEvaluator.Evaluate(matrix, ticket.Priority, ticket.IsLineStop, ticket.CreatedAt, _clock.GetUtcNow());
        if (ladder.DueLevel <= ticket.EscalationLevel) return null;
        announcedLevels ??= (await MatrixAnnouncedLevelsAsync(new[] { ticket.Id }, cancellationToken)).GetValueOrDefault(ticket.Id) ?? EmptyLevels;
        var step = NextMatrixStep(ladder, ticket.EscalationLevel, announcedLevels);
        if (step == null) return null;
        var skipped = ladder.Steps.Where(s => s.Enabled && s.Level > ticket.EscalationLevel && s.Level < step.Level && !announcedLevels.Contains(s.Level)).Select(s => $"L{s.Level}").ToList();
        var reason = $"Matrix: {EscalationRowKeys.Label(ladder.RowKey)} L{step.Level} after {FormatMinutes(step.ThresholdMinutes)}"
                     + (skipped.Count > 0 ? $" (passed {string.Join(", ", skipped)} unattended)" : string.Empty);
        await ApplyLevelAsync(ticket, matrix, matrixVersion, step.Level, TicketEscalationSources.Matrix, TicketEscalationSources.MatrixActor, reason,
            thresholdMinutes: step.ThresholdMinutes, cancellationToken: cancellationToken);
        return TicketEscalationActions.Escalated;
    }

    private static readonly IReadOnlySet<int> EmptyLevels = new HashSet<int>();

    /// <summary>The highest due level above <paramref name="currentLevel"/> the matrix has not announced yet; null when there is none.</summary>
    public static EscalationLadderStep? NextMatrixStep(EscalationLadder ladder, int currentLevel, IReadOnlySet<int> announcedLevels) =>
        ladder.Steps.Where(s => s.Due && s.Level > currentLevel && !announcedLevels.Contains(s.Level)).OrderByDescending(s => s.Level).FirstOrDefault();

    /// <summary>Per ticket, the levels the matrix runner already raised it to (events with source Matrix, action Escalated).</summary>
    public async Task<Dictionary<Guid, HashSet<int>>> MatrixAnnouncedLevelsAsync(IReadOnlyCollection<Guid> ticketIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, HashSet<int>>();
        if (ticketIds.Count == 0) return result;
        var rows = await _db.TicketEscalationEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => ticketIds.Contains(e.TicketId) && e.Source == TicketEscalationSources.Matrix && e.Action == TicketEscalationActions.Escalated)
            .Select(e => new { e.TicketId, e.Level })
            .ToListAsync(cancellationToken);
        foreach (var row in rows)
        {
            if (!result.TryGetValue(row.TicketId, out var levels)) result[row.TicketId] = levels = new HashSet<int>();
            levels.Add(row.Level);
        }
        return result;
    }

    public static string FormatMinutes(int minutes) =>
        minutes < 60 ? $"{minutes} min"
        : minutes % 1440 == 0 ? $"{minutes / 1440} d"
        : minutes % 60 == 0 ? $"{minutes / 60} h"
        : $"{minutes / 60} h {minutes % 60} min";

    // ------------------------------------------------------------------ read models

    /// <summary>The escalation of a ticket visible to the caller (null otherwise), with the people each enabled level resolves to.</summary>
    public async Task<TicketEscalationState?> GetTicketStateAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        var ticket = await _db.MaintenanceTickets.AsNoTracking().Include(t => t.Machine).FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null) return null;
        var (matrix, version) = await MatrixForAsync(ticket.OrganizationId, cancellationToken);
        var events = await _db.TicketEscalationEvents.AsNoTracking().Where(e => e.TicketId == ticketId).OrderBy(e => e.OccurredAt).Take(500).ToListAsync(cancellationToken);
        var state = TicketEscalationState.Build(ticket, matrix, version, events, _clock.GetUtcNow());
        await FillRecipientsAsync(ticket, state, cancellationToken);
        return state;
    }

    /// <summary>A real or hypothetical ticket under the saved matrix or a draft.</summary>
    public async Task<TicketEscalationState?> PreviewAsync(EscalationPreviewRequest request, string organizationKey, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        MaintenanceTicket ticket;
        List<TicketEscalationEvent> events = new();
        if (request.TicketId is { } id)
        {
            var real = await _db.MaintenanceTickets.AsNoTracking().Include(t => t.Machine).FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
            if (real == null) return null;
            ticket = real;
            events = await _db.TicketEscalationEvents.AsNoTracking().Where(e => e.TicketId == id).Take(500).ToListAsync(cancellationToken);
        }
        else
        {
            ticket = new MaintenanceTicket
            {
                Id = Guid.Empty,
                Title = "Hypothetical ticket",
                Priority = string.IsNullOrWhiteSpace(request.Priority) ? "Medium" : request.Priority!,
                IsLineStop = request.IsLineStop,
                CreatedAt = now.AddMinutes(-Math.Clamp(request.ElapsedMinutes, 0, EscalationMatrixRules.MaxThresholdMinutes * 2)),
                MachineId = request.StationId,
                OrganizationId = organizationKey == PlatformKey ? null : organizationKey
            };
        }
        EscalationMatrixDefinition matrix;
        int version;
        if (request.Definition != null)
        {
            matrix = request.Definition.Normalize();
            version = -1;
        }
        else if (request.TicketId != null)
        {
            (matrix, version) = await MatrixForAsync(ticket.OrganizationId, cancellationToken);
        }
        else
        {
            var document = await GetMatrixAsync(organizationKey, cancellationToken);
            (matrix, version) = (document.Definition, document.Version);
        }
        var state = TicketEscalationState.Build(ticket, matrix, version, events, now);
        if (request.TicketId == null)
        {
            // A hypothetical ticket has no level yet: show what the matrix would have reached by now.
            var due = state.Ladder.Where(s => s.Due).Select(s => s.Level).DefaultIfEmpty(0).Max();
            state.Level = due;
            state.IsEscalated = due > 0;
            state.LevelName = matrix.Level(due)?.Name;
            foreach (var step in state.Ladder)
            {
                step.Reached = step.Due;
                step.Current = step.Level == due;
            }
            var next = state.Ladder.FirstOrDefault(s => s.Enabled && s.Level > due);
            state.NextLevel = next?.Level;
            state.NextLevelName = next?.Name;
            state.NextDueAt = next?.DueAt;
            state.NextTarget = next?.TargetLabel;
        }
        await FillRecipientsAsync(ticket, state, cancellationToken);
        return state;
    }

    private async Task FillRecipientsAsync(MaintenanceTicket ticket, TicketEscalationState state, CancellationToken cancellationToken)
    {
        foreach (var step in state.Ladder.Where(s => s.Enabled))
        {
            var (label, recipients) = await ResolveTargetAsync(ticket, new EscalationTargetDefinition { Kind = step.TargetKind, Value = step.TargetValue, Label = step.TargetLabel }, cancellationToken);
            step.TargetLabel = label;
            step.Recipients = recipients;
            if (state.NextLevel == step.Level) state.NextTarget = label;
        }
    }

    /// <summary>
    /// Escalated open tickets by level with their next level, the KPI strip and the per-day timeline of the last
    /// <paramref name="days"/> days, for the caller's organization (the context's tenant filter) and its matrix.
    /// </summary>
    public async Task<EscalationOverview> GetOverviewAsync(string organizationKey, int days, CancellationToken cancellationToken = default)
    {
        days = Math.Clamp(days, 1, 31);
        var now = _clock.GetUtcNow();
        var document = await GetMatrixAsync(organizationKey, cancellationToken);
        // Day buckets are calendar days of the organisation's time zone (UTC for the platform view and by default).
        var zoneId = await _db.GetOrganizationTimeZoneIdAsync(organizationKey == PlatformKey ? null : organizationKey, cancellationToken);
        var zone = OrganizationTimeZones.ResolveOrUtc(zoneId);
        var overview = new EscalationOverview { GeneratedAt = now, Days = days, TimeZone = zoneId, RunnerLastRunAt = document.RunnerLastRunAt, MatrixVersion = document.Version };

        // An unscoped caller (platform administrator, plant director) who names an organisation gets that
        // organisation's tickets and events, like its matrix; without one, everything. A tenant's context filter
        // already limits both to its organisation.
        var onlyOrganization = _db.CurrentOrganizationId == null && organizationKey != PlatformKey ? organizationKey : null;
        var tickets = _db.MaintenanceTickets.AsNoTracking();
        var events = _db.TicketEscalationEvents.AsNoTracking();
        if (onlyOrganization != null)
        {
            tickets = tickets.Where(t => t.OrganizationId == onlyOrganization);
            events = events.Where(e => e.OrganizationId == onlyOrganization);
        }

        var active = await tickets.Include(t => t.Machine)
            .Where(t => t.IsEscalated && t.Status != "Resolved" && t.Status != "Closed")
            .OrderByDescending(t => t.EscalationLevel).ThenBy(t => t.EscalationLevelReachedAt)
            .Take(500)
            .ToListAsync(cancellationToken);
        var activeIds = active.Select(t => t.Id).ToList();
        var activeEvents = await events.Where(e => activeIds.Contains(e.TicketId)).ToListAsync(cancellationToken);
        var matrices = new Dictionary<string, (EscalationMatrixDefinition, int)>();
        foreach (var ticket in active)
        {
            var key = KeyOf(ticket.OrganizationId);
            if (!matrices.TryGetValue(key, out var m)) matrices[key] = m = await MatrixForAsync(ticket.OrganizationId, cancellationToken);
            var state = TicketEscalationState.Build(ticket, m.Item1, m.Item2, activeEvents.Where(e => e.TicketId == ticket.Id), now);
            state.Ladder.ForEach(s => s.Recipients = new());
            overview.Active.Add(state);
        }

        var levelCount = Math.Max(document.Definition.Levels.Count, active.Select(t => t.EscalationLevel).DefaultIfEmpty(0).Max());
        for (var i = 1; i <= levelCount; i++)
        {
            overview.Levels.Add(new EscalationOverviewLevel
            {
                Level = i,
                Name = document.Definition.Level(i)?.Name ?? $"L{i}",
                Active = overview.Active.Count(a => a.Level == i)
            });
        }

        var dayWindows = OrganizationTimeZones.LastDays(now, zone, days);
        var since = dayWindows[0].Start;
        // Only the columns the counts need, newest first: if a window ever holds more than the cap, the oldest
        // days lose events (and the overview says so), never the newest.
        var windowEvents = await events.Where(e => e.OccurredAt >= since)
            .OrderByDescending(e => e.OccurredAt)
            .Select(e => new OverviewEvent(e.TicketId, e.Action, e.Source, e.Level, e.OccurredAt))
            .Take(MaxOverviewEvents + 1)
            .ToListAsync(cancellationToken);
        overview.Truncated = windowEvents.Count > MaxOverviewEvents;
        if (overview.Truncated) windowEvents.RemoveAt(windowEvents.Count - 1);
        windowEvents.Reverse();
        foreach (var day in dayWindows)
        {
            var dayEvents = windowEvents.Where(e => e.Action == TicketEscalationActions.Escalated && day.Contains(e.OccurredAt)).ToList();
            overview.Timeline.Add(new EscalationOverviewDay
            {
                Date = day.Key,
                Start = day.Start,
                End = day.End,
                PerLevel = Enumerable.Range(1, levelCount).Select(l => dayEvents.Count(e => e.Level == l)).ToList(),
                Automatic = dayEvents.Count(e => e.Source != TicketEscalationSources.Manual),
                Manual = dayEvents.Count(e => e.Source == TicketEscalationSources.Manual)
            });
        }

        // Escalation episodes closed in the window: from the first Escalated event after the previous close.
        var closes = windowEvents.Where(e => e.Action is TicketEscalationActions.Closed or TicketEscalationActions.Deescalated).ToList();
        var closedTicketIds = closes.Select(e => e.TicketId).Distinct().ToList();
        var closedHistory = new List<OverviewEvent>();
        foreach (var chunk in closedTicketIds.Chunk(1000))
        {
            closedHistory.AddRange(await events
                .Where(e => chunk.Contains(e.TicketId) && e.OccurredAt >= since.AddDays(-31))
                .Select(e => new OverviewEvent(e.TicketId, e.Action, e.Source, e.Level, e.OccurredAt))
                .ToListAsync(cancellationToken));
        }
        closedHistory = closedHistory.OrderBy(e => e.OccurredAt).ToList();
        var durations = new List<double>();
        foreach (var group in closedHistory.GroupBy(e => e.TicketId))
        {
            DateTimeOffset? start = null;
            foreach (var e in group)
            {
                if (e.Action == TicketEscalationActions.Escalated) start ??= e.OccurredAt;
                else if (start != null)
                {
                    if (e.OccurredAt >= since) durations.Add((e.OccurredAt - start.Value).TotalMinutes);
                    start = null;
                }
            }
        }

        overview.Kpis = new EscalationOverviewKpis
        {
            ActiveTotal = overview.Active.Count,
            ActiveAutomatic = overview.Active.Count(a => a.Source is not null and not TicketEscalationSources.Manual),
            ActiveManual = overview.Active.Count(a => a.Source is null or TicketEscalationSources.Manual),
            NextLevelWithinHour = overview.Active.Count(a => a.NextDueAt is { } due && due - now <= TimeSpan.FromHours(1)),
            ReachedInWindow = windowEvents.Count(e => e.Action == TicketEscalationActions.Escalated),
            ClosedInWindow = closes.Count,
            MeanMinutesToDeescalate = durations.Count == 0 ? null : Math.Round(durations.Average(), 1)
        };
        return overview;
    }

    /// <summary>Most escalation events an overview window is computed from.</summary>
    public const int MaxOverviewEvents = 200_000;

    /// <summary>The columns of an escalation event the overview counts with.</summary>
    private sealed record OverviewEvent(Guid TicketId, string Action, string Source, int Level, DateTimeOffset OccurredAt);

    /// <summary>Groups, users and roles for the editor's target pickers (the caller's organization and shared rows).</summary>
    public async Task<EscalationDirectory> GetDirectoryAsync(string organizationKey, CancellationToken cancellationToken = default)
    {
        var groups = await _db.PersonnelGroups.AsNoTracking()
            .OrderBy(g => g.Name)
            .Select(g => new { g.Id, g.Name, g.Discipline, Members = g.Members.Count })
            .Take(500)
            .ToListAsync(cancellationToken);
        var users = _db.AuthUsers.AsNoTracking().AsQueryable();
        if (organizationKey != PlatformKey)
        {
            var members = _db.AuthMembers.AsNoTracking().Where(m => m.OrganizationId == organizationKey).Select(m => m.UserId);
            users = users.Where(u => members.Contains(u.Id));
        }
        var userRows = await users.OrderBy(u => u.Name).Take(1000).Select(u => new { u.Id, u.Name, u.Email, u.Role }).ToListAsync(cancellationToken);
        return new EscalationDirectory
        {
            Groups = groups.Select(g => new EscalationDirectoryEntry(g.Id.ToString(), g.Name, $"{g.Discipline} · {g.Members} members")).ToList(),
            Users = userRows.Select(u => new EscalationDirectoryEntry(u.Id, string.IsNullOrWhiteSpace(u.Name) ? u.Email : u.Name, u.Role)).ToList(),
            Roles = HeimdallRoles.All.Select(r => new EscalationDirectoryEntry(r, r)).ToList()
        };
    }

    private static string? Truncate(string? value, int max) => value == null ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value, max);
}
