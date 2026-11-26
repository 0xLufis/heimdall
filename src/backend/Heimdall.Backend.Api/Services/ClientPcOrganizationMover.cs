using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

/// <summary>
/// Assigns a client PC to an organisation, or moves it to another one (<c>PUT api/v1/ClientPc/{id}/organization</c>,
/// <c>SystemAdministration</c> only). What belongs to the PC moves with it in one transaction: the PC row, its stations
/// (the machines it controls that were in the PC's old organisation, with their sub-machines), the inventory rows attached
/// to the PC or to those stations (agent-reported hardware included), and the PC's and stations' own history (agent events,
/// queued commands, metric and telemetry minutes, diagnostic snapshots, crash reports, component telemetry bindings).
/// The move is refused (<see cref="ClientPcOrganizationMove.Conflicts"/>) when it would leave a row of one organisation
/// referencing a row of another: a station of a third organisation controlled by the PC, another organisation's PC
/// controlling a moved station, a moved station in another organisation's machine group or under its parent machine,
/// another organisation's open ticket, alert rule, active certificate or inventory item on the PC or a moved station.
/// Global rows (no organisation) never block: tenants only read them. Closed tickets, alert events and stock movements
/// keep the organisation they were written in (they record what happened there).
/// </summary>
public static class ClientPcOrganizationMover
{
    /// <summary>Ticket statuses after which a ticket is history, not an open reference.</summary>
    private static readonly string[] FinishedTicketStatuses = ["Resolved", "Closed"];

    /// <summary>
    /// Moves the PC <paramref name="clientPcId"/> to <paramref name="targetOrganizationId"/> and writes the audit row.
    /// Null when the PC does not exist. Reads and writes without the tenant filter (the caller is a system administrator,
    /// whose active organisation must not hide the PC or its rows).
    /// </summary>
    public static async Task<ClientPcOrganizationMove?> MoveAsync(AppDbContext db, Guid clientPcId, string targetOrganizationId,
        string actorId, string? actorName, CancellationToken cancellationToken = default)
    {
        var pc = await db.ClientPcs.IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == clientPcId, cancellationToken);
        if (pc == null) return null;
        var source = pc.OrganizationId;
        var target = targetOrganizationId;
        if (source == target)
        {
            // Assigning a registered, not yet reported PC to the organisation that claimed it confirms the claim up front.
            if (Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(pc.SystemMetadata) != null)
            {
                pc.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithOrganizationClaim(pc.SystemMetadata, null, DateTimeOffset.UtcNow);
                await db.SaveChangesAsync(cancellationToken);
            }
            return new ClientPcOrganizationMove(source, target, [], Unchanged: true);
        }

        var conflicts = new List<string>();
        bool Foreign(string? organizationId) => organizationId != null && organizationId != target;

        // Stations: every machine the PC controls. Those of the PC's organisation (or, for a PC without one, the shared
        // stations) move; a station of a third organisation cannot stay under a PC of the target.
        var controlledIds = await db.StationControllers.AsNoTracking().Where(sc => sc.ClientPcId == pc.Id).Select(sc => sc.MachineId).ToListAsync(cancellationToken);
        var controlled = await db.Machines.IgnoreQueryFilters().Where(m => controlledIds.Contains(m.Id)).ToListAsync(cancellationToken);
        foreach (var station in controlled.Where(m => m.OrganizationId != source && Foreign(m.OrganizationId)))
        {
            conflicts.Add($"Station {station.Id} ({station.Name}) belongs to organisation {station.OrganizationId}.");
        }
        var moved = controlled.Where(m => m.OrganizationId == source).ToDictionary(m => m.Id);
        // Sub-machines of a moved station move with it (when they are in the same organisation).
        var frontier = moved.Keys.ToList();
        while (frontier.Count > 0)
        {
            var children = await db.Machines.IgnoreQueryFilters()
                .Where(m => m.ParentMachineId != null && frontier.Contains(m.ParentMachineId.Value)).ToListAsync(cancellationToken);
            frontier = [];
            foreach (var child in children.Where(c => !moved.ContainsKey(c.Id)))
            {
                if (child.OrganizationId == source) { moved[child.Id] = child; frontier.Add(child.Id); }
                else if (Foreign(child.OrganizationId)) conflicts.Add($"Sub-machine {child.Id} ({child.Name}) of a moved station belongs to organisation {child.OrganizationId}.");
            }
        }
        var stationIds = moved.Keys.ToList();

        foreach (var station in moved.Values)
        {
            if (station.ParentMachineId is { } parentId && !moved.ContainsKey(parentId))
            {
                var parentOrganization = await db.Machines.IgnoreQueryFilters().Where(m => m.Id == parentId).Select(m => m.OrganizationId).FirstOrDefaultAsync(cancellationToken);
                if (Foreign(parentOrganization)) conflicts.Add($"Station {station.Id} ({station.Name}) is part of machine {parentId} of organisation {parentOrganization}.");
            }
        }

        var otherControllers = await db.StationControllers.AsNoTracking()
            .Where(sc => stationIds.Contains(sc.MachineId) && sc.ClientPcId != pc.Id)
            .Join(db.ClientPcs.IgnoreQueryFilters(), sc => sc.ClientPcId, p => p.Id, (sc, p) => new { sc.MachineId, PcId = p.Id, p.OrganizationId })
            .ToListAsync(cancellationToken);
        foreach (var other in otherControllers.Where(o => Foreign(o.OrganizationId)))
        {
            conflicts.Add($"Station {other.MachineId} is also controlled by client PC {other.PcId} of organisation {other.OrganizationId}.");
        }

        var groupIds = moved.Values
            .SelectMany(m => new[] { m.SubLineGroupId, m.LineGroupId, m.ProjectGroupId, m.BusinessUnitGroupId })
            .Where(g => g != null).Select(g => g!.Value).ToList();
        groupIds.AddRange(await db.MachineGroupMemberships.AsNoTracking().Where(g => stationIds.Contains(g.MachineId)).Select(g => g.GroupId).ToListAsync(cancellationToken));
        var groups = await db.MachineGroups.IgnoreQueryFilters().AsNoTracking().Where(g => groupIds.Contains(g.Id))
            .Select(g => new { g.Id, g.Name, g.OrganizationId }).ToListAsync(cancellationToken);
        foreach (var group in groups.Where(g => Foreign(g.OrganizationId)))
        {
            conflicts.Add($"A moved station is in machine group {group.Id} ({group.Name}) of organisation {group.OrganizationId}.");
        }

        var tickets = await db.MaintenanceTickets.IgnoreQueryFilters().AsNoTracking()
            .Where(t => (t.ClientPcId == pc.Id || (t.MachineId != null && stationIds.Contains(t.MachineId.Value)))
                        && !FinishedTicketStatuses.Contains(t.Status))
            .Select(t => new { t.Id, t.TicketNumber, t.OrganizationId }).ToListAsync(cancellationToken);
        foreach (var ticket in tickets.Where(t => Foreign(t.OrganizationId)))
        {
            conflicts.Add($"Open ticket {ticket.TicketNumber ?? ticket.Id.ToString()} of organisation {ticket.OrganizationId} references the client PC or a moved station.");
        }

        var rules = await db.AlertRules.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.MachineId != null && stationIds.Contains(r.MachineId.Value))
            .Select(r => new { r.Id, r.Name, r.OrganizationId }).ToListAsync(cancellationToken);
        foreach (var rule in rules.Where(r => Foreign(r.OrganizationId)))
        {
            conflicts.Add($"Alert rule {rule.Id} ({rule.Name}) of organisation {rule.OrganizationId} watches a moved station.");
        }

        var certificates = await db.ClientCertificates.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.ClientPcId == pc.Id && c.RevokedAt == null && c.Status == "Active")
            .Select(c => new { c.Id, c.Thumbprint, c.OrganizationId }).ToListAsync(cancellationToken);
        foreach (var certificate in certificates.Where(c => Foreign(c.OrganizationId)))
        {
            conflicts.Add($"Active certificate {certificate.Thumbprint} of organisation {certificate.OrganizationId} is bound to the client PC; revoke it first.");
        }

        // Inventory rows on the PC or a moved station, and their children: the old organisation's (and, for a PC without
        // one, the shared ones) move; a third organisation's part blocks.
        var items = await db.InventoryItems.IgnoreQueryFilters()
            .Where(i => !stationIds.Contains(i.Id) && (i.ClientPcId == pc.Id || (i.MachineId != null && stationIds.Contains(i.MachineId.Value))))
            .ToListAsync(cancellationToken);
        var itemsById = items.ToDictionary(i => i.Id);
        var parents = items.Select(i => i.Id).ToList();
        while (parents.Count > 0)
        {
            var children = await db.InventoryItems.IgnoreQueryFilters()
                .Where(i => i.ParentId != null && parents.Contains(i.ParentId.Value)).ToListAsync(cancellationToken);
            parents = [];
            foreach (var child in children.Where(c => !itemsById.ContainsKey(c.Id) && !moved.ContainsKey(c.Id)))
            {
                itemsById[child.Id] = child;
                parents.Add(child.Id);
            }
        }
        foreach (var item in itemsById.Values.Where(i => i.OrganizationId != source && Foreign(i.OrganizationId)))
        {
            conflicts.Add($"Inventory item {item.Id} ({item.Name}) of organisation {item.OrganizationId} is attached to the client PC or a moved station.");
        }

        if (conflicts.Count > 0) return new ClientPcOrganizationMove(source, target, conflicts, Unchanged: true);

        var movedItems = itemsById.Values.Where(i => i.OrganizationId == source).ToList();
        pc.OrganizationId = target;
        // The system administrator decided: an organisation's pending claim on the PC is settled (confirmed or not).
        if (Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(pc.SystemMetadata) != null)
        {
            pc.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithOrganizationClaim(pc.SystemMetadata, null, DateTimeOffset.UtcNow);
        }
        foreach (var station in moved.Values) station.OrganizationId = target;
        foreach (var item in movedItems) item.OrganizationId = target;

        db.AuditLogs.Add(new AuditLog
        {
            UserId = actorId,
            UserName = actorName,
            Action = source == null ? "ClientPcOrganizationAssigned" : "ClientPcOrganizationMoved",
            EntityType = nameof(ClientPc),
            EntityId = pc.Id.ToString(),
            OldValuesJson = System.Text.Json.JsonSerializer.Serialize(new { organizationId = source }),
            NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new
            {
                organizationId = target,
                stations = stationIds,
                inventoryItems = movedItems.Count
            }),
            // The PC's owner from now on reads the record; platform administrators read every organisation's.
            OrganizationId = target
        });

        var relational = db.Database.IsRelational();
        await using var transaction = relational ? await db.Database.BeginTransactionAsync(cancellationToken) : null;
        await db.SaveChangesAsync(cancellationToken);
        await RestampAsync(db.AgentEvents.IgnoreQueryFilters().Where(e => e.ClientPcId == pc.Id), e => e.OrganizationId = target,
            s => s.SetProperty(e => e.OrganizationId, target), relational, db, cancellationToken);
        await RestampAsync(db.QueuedAgentCommands.IgnoreQueryFilters().Where(c => c.ClientPcId == pc.Id), c => c.OrganizationId = target,
            s => s.SetProperty(c => c.OrganizationId, target), relational, db, cancellationToken);
        await RestampAsync(db.ClientPcMetricMinutes.IgnoreQueryFilters().Where(m => m.ClientPcId == pc.Id), m => m.OrganizationId = target,
            s => s.SetProperty(m => m.OrganizationId, target), relational, db, cancellationToken);
        await RestampAsync(db.DiagnosticSnapshots.IgnoreQueryFilters().Where(d => d.ClientPcId == pc.Id), d => d.OrganizationId = target,
            s => s.SetProperty(d => d.OrganizationId, target), relational, db, cancellationToken);
        await RestampAsync(db.AgentCrashReports.IgnoreQueryFilters().Where(r => r.ClientPcId == pc.Id), r => r.OrganizationId = target,
            s => s.SetProperty(r => r.OrganizationId, target), relational, db, cancellationToken);
        await RestampAsync(db.StationTelemetryMinutes.IgnoreQueryFilters().Where(m => stationIds.Contains(m.MachineId)), m => m.OrganizationId = target,
            s => s.SetProperty(m => m.OrganizationId, target), relational, db, cancellationToken);
        await RestampAsync(db.ComponentTelemetryBindings.IgnoreQueryFilters().Where(b => stationIds.Contains(b.MachineId)), b => b.OrganizationId = target,
            s => s.SetProperty(b => b.OrganizationId, target), relational, db, cancellationToken);
        if (transaction != null) await transaction.CommitAsync(cancellationToken);

        return new ClientPcOrganizationMove(source, target, [], Unchanged: false, StationIds: stationIds, InventoryItemCount: movedItems.Count);
    }

    /// <summary>Sets the organisation of every row of <paramref name="rows"/>: one UPDATE on PostgreSQL, tracked otherwise (tests).</summary>
    private static async Task RestampAsync<T>(IQueryable<T> rows, Action<T> set,
        Action<Microsoft.EntityFrameworkCore.Query.UpdateSettersBuilder<T>> setters, bool relational, AppDbContext db,
        CancellationToken cancellationToken) where T : class
    {
        if (relational)
        {
            await rows.ExecuteUpdateAsync(setters, cancellationToken);
            return;
        }
        foreach (var row in await rows.ToListAsync(cancellationToken)) set(row);
        await db.SaveChangesAsync(cancellationToken);
    }
}

/// <summary>Outcome of <see cref="ClientPcOrganizationMover.MoveAsync"/>.</summary>
/// <param name="PreviousOrganizationId">The PC's organisation before (null: none).</param>
/// <param name="OrganizationId">The requested organisation.</param>
/// <param name="Conflicts">Cross-organisation references that refused the move (empty when it happened or was a no-op).</param>
/// <param name="Unchanged">True when nothing was written (refused, or the PC was already there).</param>
/// <param name="StationIds">Stations that moved with the PC.</param>
/// <param name="InventoryItemCount">Inventory rows that moved with the PC and its stations.</param>
public sealed record ClientPcOrganizationMove(string? PreviousOrganizationId, string OrganizationId, IReadOnlyList<string> Conflicts,
    bool Unchanged, IReadOnlyList<Guid>? StationIds = null, int InventoryItemCount = 0);
