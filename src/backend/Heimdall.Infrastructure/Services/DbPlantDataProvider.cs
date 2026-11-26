namespace Heimdall.Infrastructure.Services;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services.LuaAccess;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Database-backed implementation of ILuaPlantDataProvider for the Heimdall production backend.
/// Machines, groups (machine + personnel), tickets and machine custom fields are read from and
/// written to PostgreSQL. Telemetry is served from a bounded process-local ring buffer fed by
/// the Lua telemetry evaluation pipeline (there is no historical telemetry store yet). Task board calls go to the
/// host's <see cref="ILuaTaskBoard"/> (the backend's task board service, so moving a task to Done closes tickets the same
/// way the board does); without one the task API sees an empty board and refuses writes.
/// </summary>
public class DbPlantDataProvider : ILuaPlantDataProvider, ILuaWriteAccessCheck
{
    /// <summary>Key inside <see cref="BaseInventoryItem.Metadata"/> holding Lua-managed custom fields.</summary>
    public const string CustomFieldsMetadataKey = "luaCustomFields";

    private const int MaxCustomFieldsPerMachine = 100;
    private const int MaxCustomFieldKeyLength = 64;
    private const int MaxCustomFieldValueBytes = 8 * 1024;
    private const int MaxListResults = 1000;

    /// <summary>The tenant scope of a user without an organisation (<c>TenantScopeMiddleware.NoOrganizationSentinel</c>).</summary>
    private const string NoOrganizationScope = TenantWriteScope.NoOrganizationScope;
    private const int MaxTelemetryMachines = 10_000;
    private const int MaxTelemetryMetricsPerMachine = 200;
    private const int MaxTelemetryPointsPerSeries = 200;

    private readonly AppDbContext _context;
    private readonly IMachineGroupRepository _machineGroupRepository;
    private readonly IMaintenanceTicketRepository _ticketRepository;
    private readonly ILogger<DbPlantDataProvider> _logger;
    private readonly ILuaTaskBoard? _taskBoard;
    /// <summary>The access of the run in this scope (run-as user, grants, schedule targets); null or not enforced = the behaviour before run-as identities.</summary>
    private readonly LuaRunAccess? _access;
    /// <summary>Announces ticket status changes and escalations like the REST API (null in hosts without SignalR).</summary>
    private readonly ITicketChangeNotifier? _ticketChanges;

    // Recent telemetry points per machine/metric. Process-local and bounded in every dimension.
    private static readonly ConcurrentDictionary<string, ConcurrentDictionary<string, List<(double Value, DateTimeOffset Timestamp)>>> _telemetryBuffer
        = new(StringComparer.OrdinalIgnoreCase);

    public DbPlantDataProvider(
        AppDbContext context,
        IMachineGroupRepository machineGroupRepository,
        IMaintenanceTicketRepository ticketRepository,
        ILogger<DbPlantDataProvider> logger,
        ILuaTaskBoard? taskBoard = null,
        LuaRunAccess? access = null,
        ITicketChangeNotifier? ticketChanges = null)
    {
        _access = access;
        _ticketChanges = ticketChanges;
        _context = context;
        _machineGroupRepository = machineGroupRepository;
        _ticketRepository = ticketRepository;
        _logger = logger;
        _taskBoard = taskBoard;
    }

    // --- ACCESS (run-as user, grants, schedule targets) ---

    private bool AccessEnforced => _access is { Enforced: true };

    /// <summary>True (and logged) when the run may not perform a write needing <paramref name="right"/> on a row of <paramref name="organizationId"/>.</summary>
    private bool Denied(string right, string? organizationId, string action)
    {
        // A write-scoped run (a trigger, or any run a tenant starts) writes only its scope's rows, whatever its run-as
        // user may do elsewhere: refused here with a reason (and in dry runs), and by SaveChanges as the last line.
        if (_context.EnforceWriteScope && !_context.InWriteScope(organizationId))
        {
            var reason = $"{action} refused: the row belongs to {(string.IsNullOrEmpty(organizationId) ? "no organisation (shared)" : "another organisation")}, outside this run's write scope";
            _access?.Refusals.Add(reason);
            _logger.LogWarning("Lua {Action} refused: {Reason}", action, reason);
            return true;
        }
        if (_access == null || _access.Allows(right, organizationId)) return false;
        _logger.LogWarning("Lua {Action} refused: {Reason}", action, _access.Refusals[^1]);
        return true;
    }

    /// <summary>True (and recorded) when a confined run touches a station outside its schedule's targets.</summary>
    private bool OutsideTargets(Guid? machineId, string action)
    {
        if (_access is not { Confined: true }) return false;
        if (machineId is { } id && _access.MachineInTargets(id)) return false;
        _access.RefuseOutsideTargets(action);
        return true;
    }

    /// <summary>The organisation rows written in this scope get (null: the platform scope or a user without organisation).</summary>
    private string? ScopeOrganization => _context.CurrentOrganizationId == NoOrganizationScope ? null : _context.CurrentOrganizationId;

    // --- MACHINES ---
    public async Task<Machine?> GetMachineAsync(string machineId, CancellationToken cancellationToken = default)
    {
        var machine = await FindMachineAsync(machineId, cancellationToken);
        // A confined run does not see stations outside its targets.
        return machine != null && OutsideTargets(machine.Id, $"machine '{machineId}'") ? null : machine;
    }

    private async Task<Machine?> FindMachineAsync(string machineId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(machineId)) return null;

        if (Guid.TryParse(machineId, out var guid))
        {
            var byGuid = await _context.Machines.FirstOrDefaultAsync(m => m.Id == guid, cancellationToken);
            if (byGuid != null) return byGuid;
        }

        return await _context.Machines
            .FirstOrDefaultAsync(m => m.CustomIdentifier == machineId || m.Name == machineId, cancellationToken);
    }

    public async Task<IReadOnlyList<Machine>> ListMachinesAsync(string? status = null, string? machineType = null, string? lineGroupId = null, CancellationToken cancellationToken = default)
    {
        var query = _context.Machines.AsNoTracking().AsQueryable();
        if (_access is { Confined: true })
        {
            var targets = _access.TargetMachineIds!.ToList();
            query = query.Where(m => targets.Contains(m.Id));
        }

        if (!string.IsNullOrEmpty(status))
        {
            query = query.Where(m => m.Status == status);
        }

        if (!string.IsNullOrEmpty(machineType))
        {
            query = query.Where(m => m.MachineType == machineType);
        }

        if (!string.IsNullOrEmpty(lineGroupId))
        {
            if (Guid.TryParse(lineGroupId, out var lGuid))
            {
                query = query.Where(m => m.LineGroupId == lGuid || m.SubLineGroupId == lGuid);
            }
            else
            {
                query = query.Where(m => m.GroupId == lineGroupId);
            }
        }

        return await query.OrderBy(m => m.Name).Take(MaxListResults).ToListAsync(cancellationToken);
    }

    public async Task<bool> UpdateMachineStatusAsync(string machineId, string status, string? reason = null, CancellationToken cancellationToken = default)
    {
        var machine = await GetMachineAsync(machineId, cancellationToken);
        if (machine == null) return false;
        if (Denied(LuaAccessRights.MachinesWrite, machine.OrganizationId, "machines.set_status")) return false;

        machine.Status = status;
        machine.OperationalState = status;
        if (!string.IsNullOrEmpty(reason) && string.Equals(status, "decommissioned", StringComparison.OrdinalIgnoreCase))
        {
            machine.DecommissionReason = reason;
        }

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> SetMachineCustomFieldAsync(string machineId, string key, object? value, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > MaxCustomFieldKeyLength) return false;

        var machine = await GetMachineAsync(machineId, cancellationToken);
        if (machine == null) return false;
        if (Denied(LuaAccessRights.MachinesWrite, machine.OrganizationId, "machines.set_field")) return false;

        var valueNode = JsonSerializer.SerializeToNode(value);
        if (valueNode != null && valueNode.ToJsonString().Length > MaxCustomFieldValueBytes) return false;

        var root = machine.Metadata != null
            ? JsonNode.Parse(machine.Metadata.RootElement.GetRawText()) as JsonObject ?? new JsonObject()
            : new JsonObject();
        var fields = root[CustomFieldsMetadataKey] as JsonObject ?? new JsonObject();
        if (!fields.ContainsKey(key) && fields.Count >= MaxCustomFieldsPerMachine) return false;

        fields[key] = valueNode;
        root[CustomFieldsMetadataKey] = fields;
        machine.Metadata = JsonDocument.Parse(root.ToJsonString());

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<object?> GetMachineCustomFieldAsync(string machineId, string key, CancellationToken cancellationToken = default)
    {
        var machine = await GetMachineAsync(machineId, cancellationToken);
        if (machine?.Metadata == null) return null;

        if (machine.Metadata.RootElement.ValueKind == JsonValueKind.Object &&
            machine.Metadata.RootElement.TryGetProperty(CustomFieldsMetadataKey, out var fields) &&
            fields.ValueKind == JsonValueKind.Object &&
            fields.TryGetProperty(key, out var value))
        {
            return value.Clone();
        }
        return null;
    }

    // --- GROUPINGS ---
    // Supported group types: "machine" (MachineGroups + memberships) and "user" (PersonnelGroups).
    // Other types have no backing store and are reported as unsupported rather than faked.

    public async Task<object?> GetGroupAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (IsMachineGroup(groupType))
        {
            return await ResolveMachineGroupAsync(groupId, cancellationToken);
        }
        if (IsUserGroup(groupType))
        {
            var group = await ResolvePersonnelGroupAsync(groupId, cancellationToken);
            return group == null ? null : new { Id = group.Id.ToString(), group.Name, group.Description, GroupType = "user" };
        }
        return null;
    }

    public async Task<IReadOnlyList<object>> ListGroupsAsync(string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (IsMachineGroup(groupType))
        {
            var groups = await _machineGroupRepository.GetAllAsync(cancellationToken);
            return groups.Cast<object>().ToList();
        }
        if (IsUserGroup(groupType))
        {
            var groups = await _context.PersonnelGroups.AsNoTracking()
                .OrderBy(g => g.Name)
                .Take(MaxListResults)
                .Select(g => new { Id = g.Id.ToString(), g.Name, g.Description, GroupType = "user" })
                .ToListAsync(cancellationToken);
            return groups.Cast<object>().ToList();
        }
        return Array.Empty<object>();
    }

    public async Task<IReadOnlyList<string>> GetGroupMembersAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (IsMachineGroup(groupType))
        {
            var group = await ResolveMachineGroupAsync(groupId, cancellationToken);
            if (group == null) return Array.Empty<string>();
            var gid = group.Id;

            var hierarchyMembers = await _context.Machines.AsNoTracking()
                .Where(m => m.LineGroupId == gid || m.SubLineGroupId == gid || m.ProjectGroupId == gid || m.BusinessUnitGroupId == gid)
                .Select(m => m.Id)
                .Take(MaxListResults)
                .ToListAsync(cancellationToken);
            var explicitMembers = await _context.MachineGroupMemberships.AsNoTracking()
                .Where(x => x.GroupId == gid)
                .Select(x => x.MachineId)
                .Take(MaxListResults)
                .ToListAsync(cancellationToken);

            return hierarchyMembers.Concat(explicitMembers).Distinct().Select(id => id.ToString()).ToList();
        }

        if (IsUserGroup(groupType))
        {
            var group = await ResolvePersonnelGroupAsync(groupId, cancellationToken);
            if (group == null) return Array.Empty<string>();
            return await _context.PersonnelGroupMembers.AsNoTracking()
                .Where(m => m.PersonnelGroupId == group.Id)
                .Select(m => m.UserId)
                .Take(MaxListResults)
                .ToListAsync(cancellationToken);
        }

        return Array.Empty<string>();
    }

    /// <summary>
    /// Organisation write scope of machine-group memberships changed by Lua, the same rule as
    /// <c>MachineGroupController</c> (platform administrators: any group; an organisation's groups:
    /// members of that organisation; groups without organisation: platform administrators and
    /// EngineeringAdministration). Scripts run without a user or organisation: the automation host
    /// executes them in its own scope, triggered by telemetry, schedules, SLA checks or UI actions, and
    /// only EngineeringAdministration may author them. So a script may change the platform-managed
    /// groups (no organisation), which is exactly what its authors may change through the API, and is
    /// refused for organisation-owned groups: there is no organisation membership to check, and
    /// allowing it would let any script author, or a user who merely triggers a script, rewrite
    /// another organisation's machine groups.
    /// </summary>
    public static bool ScriptMayChangeMachineGroupMembers(MachineGroup group) => string.IsNullOrWhiteSpace(group.OrganizationId);

    private bool RefuseOrganizationGroupWrite(MachineGroup group, string action)
    {
        // A confined run only changes its target groups.
        if (_access is { Confined: true } && !_access.MachineGroupInTargets(group.Id))
        {
            _access.RefuseOutsideTargets($"groups.{action} on machine group '{group.Name}'");
            return true;
        }
        // A run with an identity: the rule of MachineGroupController for its run-as user, plus the script's grants.
        if (AccessEnforced) return Denied(LuaAccessRights.MachineGroupsWrite, group.OrganizationId, $"groups.{action}");
        if (ScriptMayChangeMachineGroupMembers(group)) return false;
        _access?.Refusals.Add($"groups.{action} refused for machine group '{group.Name}': it belongs to an organisation and the script has no run-as user");
        _logger.LogWarning("Lua {Action} on machine group {Group} refused: the group belongs to organization {Organization} and scripts run without an organization",
            action, group.Id, group.OrganizationId);
        return true;
    }

    public async Task<bool> AddGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (IsMachineGroup(groupType))
        {
            var group = await ResolveMachineGroupAsync(groupId, cancellationToken);
            var machine = await GetMachineAsync(memberId, cancellationToken);
            if (group == null || machine == null) return false;
            if (RefuseOrganizationGroupWrite(group, "add_member")) return false;

            // Both member stores (machine_ids_json and the membership rows), like the REST API.
            return await _machineGroupRepository.AddMembersAsync(group.Id, new[] { machine.Id }, "LuaAutomation", cancellationToken);
        }

        if (IsUserGroup(groupType))
        {
            if (memberId.Length > 128) return false;
            var group = await ResolvePersonnelGroupAsync(groupId, cancellationToken);
            if (group == null) return false;
            if (Denied(LuaAccessRights.PersonnelGroupsWrite, group.OrganizationId, "groups.add_member")) return false;

            bool exists = await _context.PersonnelGroupMembers
                .AnyAsync(m => m.PersonnelGroupId == group.Id && m.UserId == memberId, cancellationToken);
            if (!exists)
            {
                _context.PersonnelGroupMembers.Add(new PersonnelGroupMember { PersonnelGroupId = group.Id, UserId = memberId });
                await _context.SaveChangesAsync(cancellationToken);
            }
            return true;
        }

        return false;
    }

    public async Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        if (IsMachineGroup(groupType))
        {
            var group = await ResolveMachineGroupAsync(groupId, cancellationToken);
            var machine = await GetMachineAsync(memberId, cancellationToken);
            if (group == null || machine == null) return false;
            if (RefuseOrganizationGroupWrite(group, "remove_member")) return false;

            // Removes the machine from both member stores; it used to stay a member through machine_ids_json.
            return await _machineGroupRepository.RemoveMemberAsync(group.Id, machine.Id, cancellationToken);
        }

        if (IsUserGroup(groupType))
        {
            var group = await ResolvePersonnelGroupAsync(groupId, cancellationToken);
            if (group == null) return false;
            if (Denied(LuaAccessRights.PersonnelGroupsWrite, group.OrganizationId, "groups.remove_member")) return false;
            var rows = await _context.PersonnelGroupMembers
                .Where(m => m.PersonnelGroupId == group.Id && m.UserId == memberId)
                .ToListAsync(cancellationToken);
            if (rows.Count == 0) return false;
            _context.PersonnelGroupMembers.RemoveRange(rows);
            await _context.SaveChangesAsync(cancellationToken);
            return true;
        }

        return false;
    }

    public async Task<bool> IsGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default)
    {
        var members = await GetGroupMembersAsync(groupId, groupType, cancellationToken);
        if (members.Contains(memberId, StringComparer.OrdinalIgnoreCase)) return true;

        if (IsMachineGroup(groupType) && !Guid.TryParse(memberId, out _))
        {
            var machine = await GetMachineAsync(memberId, cancellationToken);
            return machine != null && members.Contains(machine.Id.ToString(), StringComparer.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool IsMachineGroup(string? groupType) =>
        string.IsNullOrEmpty(groupType) || string.Equals(groupType, "machine", StringComparison.OrdinalIgnoreCase);

    private static bool IsUserGroup(string? groupType) =>
        string.Equals(groupType, "user", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(groupType, "personnel", StringComparison.OrdinalIgnoreCase);

    private async Task<MachineGroup?> ResolveMachineGroupAsync(string groupId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return null;
        if (Guid.TryParse(groupId, out var gGuid))
        {
            return await _machineGroupRepository.GetByIdAsync(gGuid, cancellationToken);
        }
        return await _context.MachineGroups.FirstOrDefaultAsync(g => g.Name == groupId, cancellationToken);
    }

    private async Task<PersonnelGroup?> ResolvePersonnelGroupAsync(string groupId, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(groupId)) return null;
        if (Guid.TryParse(groupId, out var gGuid))
        {
            return await _context.PersonnelGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == gGuid, cancellationToken);
        }
        return await _context.PersonnelGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Name == groupId, cancellationToken);
    }

    // --- TELEMETRY ---

    /// <summary>
    /// The key of <paramref name="machineId"/>'s series in the ring buffer, or null when the run may not see that station.
    /// Ingestion writes the series under the station's id, so a custom identifier or name is resolved to it (after the
    /// visibility check). The buffer is process-wide: in a tenant scope or a confined run a script reads and writes only
    /// the series of machines it can see. An unscoped run sees every series; an argument that names no known station
    /// keeps its literal key there (a series only scripts write), and a GUID is used as is without a lookup (the hot
    /// path of telemetry ingestion).
    /// </summary>
    private async Task<string?> TelemetryKeyAsync(string machineId, CancellationToken cancellationToken)
    {
        var unscoped = _context.CurrentOrganizationId == null && _access is not { Confined: true };
        if (unscoped && Guid.TryParse(machineId, out var id)) return id.ToString();
        var machine = await GetMachineAsync(machineId, cancellationToken);
        if (machine != null) return machine.Id.ToString();
        return unscoped ? machineId : null;
    }

    public async Task<double?> GetLatestTelemetryValueAsync(string machineId, string metric, CancellationToken cancellationToken = default)
    {
        var key = await TelemetryKeyAsync(machineId, cancellationToken);
        if (key == null) return null;
        if (_telemetryBuffer.TryGetValue(key, out var metrics) &&
            metrics.TryGetValue(metric, out var series))
        {
            lock (series)
            {
                if (series.Count > 0)
                {
                    return series[^1].Value;
                }
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<(double Value, DateTimeOffset Timestamp)>> GetTelemetryHistoryAsync(string machineId, string metric, int count = 20, CancellationToken cancellationToken = default)
    {
        var key = await TelemetryKeyAsync(machineId, cancellationToken);
        if (key == null) return Array.Empty<(double, DateTimeOffset)>();
        if (_telemetryBuffer.TryGetValue(key, out var metrics) &&
            metrics.TryGetValue(metric, out var series))
        {
            lock (series)
            {
                int take = Math.Clamp(count, 0, series.Count);
                return series.Skip(series.Count - take).ToList();
            }
        }
        return Array.Empty<(double, DateTimeOffset)>();
    }

    public async Task EmitTelemetryAsync(string machineId, string metric, double value, Dictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(machineId) || string.IsNullOrWhiteSpace(metric) ||
            machineId.Length > 128 || metric.Length > 128)
        {
            return;
        }
        var key = await TelemetryKeyAsync(machineId, cancellationToken);
        if (key == null) return;
        EmitToBuffer(key, metric, value);
    }

    private void EmitToBuffer(string machineId, string metric, double value)
    {
        if (!_telemetryBuffer.TryGetValue(machineId, out var metrics))
        {
            if (_telemetryBuffer.Count >= MaxTelemetryMachines)
            {
                _logger.LogWarning("Lua telemetry buffer machine limit reached; dropping point for {MachineId}/{Metric}", machineId, metric);
                return;
            }
            metrics = _telemetryBuffer.GetOrAdd(machineId, _ => new ConcurrentDictionary<string, List<(double, DateTimeOffset)>>(StringComparer.OrdinalIgnoreCase));
        }

        if (!metrics.TryGetValue(metric, out var series))
        {
            if (metrics.Count >= MaxTelemetryMetricsPerMachine) return;
            series = metrics.GetOrAdd(metric, _ => new List<(double, DateTimeOffset)>());
        }

        lock (series)
        {
            series.Add((value, DateTimeOffset.UtcNow));
            if (series.Count > MaxTelemetryPointsPerSeries)
            {
                series.RemoveAt(0);
            }
        }
    }

    // --- TICKETS ---
    public async Task<MaintenanceTicket?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        var ticket = await _context.MaintenanceTickets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        // A confined run sees the tickets of its target stations only.
        return ticket != null && OutsideTargets(ticket.MachineId, $"ticket {ticket.TicketNumber ?? ticketId.ToString()}") ? null : ticket;
    }

    public async Task<IReadOnlyList<MaintenanceTicket>> ListTicketsAsync(string? status = null, string? machineId = null, string? priority = null, bool? isEscalated = null, CancellationToken cancellationToken = default)
    {
        var query = _context.MaintenanceTickets.AsNoTracking().AsQueryable();
        if (_access is { Confined: true })
        {
            var targets = _access.TargetMachineIds!.ToList();
            query = query.Where(t => t.MachineId != null && targets.Contains(t.MachineId.Value));
        }

        if (!string.IsNullOrEmpty(status))
            query = query.Where(t => t.Status == status);

        if (!string.IsNullOrEmpty(machineId))
        {
            Guid? mGuid = Guid.TryParse(machineId, out var parsed) ? parsed : (await GetMachineAsync(machineId, cancellationToken))?.Id;
            if (mGuid == null) return Array.Empty<MaintenanceTicket>();
            query = query.Where(t => t.MachineId == mGuid);
        }

        if (!string.IsNullOrEmpty(priority))
            query = query.Where(t => t.Priority == priority);

        if (isEscalated.HasValue)
            query = query.Where(t => t.IsEscalated == isEscalated.Value);

        return await query.OrderByDescending(t => t.CreatedAt).Take(MaxListResults).ToListAsync(cancellationToken);
    }

    public async Task<MaintenanceTicket> CreateTicketAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        // A script's ticket belongs to the scope the script runs in. A tenant user without an organisation (sentinel
        // scope) files tickets without one.
        var scope = _context.CurrentOrganizationId;
        if (scope != null) ticket.OrganizationId = scope == NoOrganizationScope ? null : scope;
        if (OutsideTargets(ticket.MachineId, "tickets.create"))
        {
            throw new LuaAccessDeniedException("tickets.create refused: the schedule is confined to its target stations and the ticket names none of them.");
        }

        // A station of an organisation files its tickets in that organisation (review r10, finding 1). A global
        // script runs in the platform scope, which writes only rows without an organisation, so its threshold
        // tickets used to be stored without one: every tenant saw another plant's alarms as shared tickets, and the
        // shared counter repeated the organisation's ticket numbers. Now such a ticket goes to the station's
        // organisation; the run-as user still needs tickets.write for that organisation (the system user of the
        // premade scripts holds it plant-wide). Only this one row is written outside the platform write scope.
        string? stationOrganization;
        try
        {
            stationOrganization = await Heimdall.Infrastructure.Repositories.MaintenanceTicketRepository
                .OrganizationForStationAsync(_context, ticket.MachineId, ticket.OrganizationId, cancellationToken);
        }
        catch (ArgumentException ex)
        {
            throw new LuaAccessDeniedException($"tickets.create refused: {ex.Message}");
        }
        var platformRunForStation = scope == null && ticket.OrganizationId == null && stationOrganization != null;
        ticket.OrganizationId = stationOrganization;

        if (platformRunForStation)
        {
            if (_access != null && !_access.Allows(LuaAccessRights.TicketsWrite, ticket.OrganizationId))
            {
                _logger.LogWarning("Lua tickets.create refused: {Reason}", _access.Refusals[^1]);
                throw new LuaAccessDeniedException(_access.Refusals[^1]);
            }
            // Nothing else may ride along on this save outside the write scope.
            if (_context.ChangeTracker.HasChanges())
            {
                throw new LuaAccessDeniedException("tickets.create refused: the run has unsaved changes outside its write scope.");
            }
            var enforce = _context.EnforceWriteScope;
            _context.EnforceWriteScope = false;
            try
            {
                return await _ticketRepository.CreateAsync(ticket);
            }
            finally
            {
                _context.EnforceWriteScope = enforce;
            }
        }

        if (Denied(LuaAccessRights.TicketsWrite, ticket.OrganizationId, "tickets.create"))
        {
            throw new LuaAccessDeniedException(_access!.Refusals[^1]);
        }
        // The REST rule for the assignee (security review r10 A3-6): an existing user, a member of the ticket's organisation.
        if (!await TicketAssignees.MayBeAssignedAsync(_context, ticket.AssignedTo, ticket.OrganizationId, cancellationToken))
        {
            var reason = $"tickets.create refused: assigned_to '{ticket.AssignedTo}' is not a known user of the ticket's organisation.";
            _access?.Refusals.Add(reason);
            throw new LuaAccessDeniedException(reason);
        }
        return await _ticketRepository.CreateAsync(ticket);
    }

    public async Task<bool> UpdateTicketStatusAsync(Guid ticketId, string status, string? notes = null, CancellationToken cancellationToken = default)
    {
        // Only the canonical statuses, as on REST (security review r10 A3-6: any string was stored, outside filters, KPIs
        // and the closure gate's comparison); a status change goes through the repository's status rule, which records
        // it in the ticket's history with the run-as user and applies the timing fields and the closure gate.
        var canonical = TicketStatuses.Canonical(status);
        if (canonical == null) return false;
        var ticket = await _ticketRepository.GetByIdAsync(ticketId);
        if (ticket == null) return false;
        if (OutsideTargets(ticket.MachineId, "tickets.set_status")) return false;
        if (Denied(LuaAccessRights.TicketsWrite, ticket.OrganizationId, "tickets.set_status")) return false;
        status = canonical;

        try
        {
            var changedBy = _access?.Identity?.UserName is { Length: > 0 } runAs ? runAs : "LuaAutomation";
            ticket = await _ticketRepository.UpdateStatusAsync(ticketId, status, changedBy) ?? ticket;
            if (!string.IsNullOrEmpty(notes))
            {
                // Resolving or closing with a text: the text is the ticket's closing note (free text only; a person adds
                // the structured fields later), unless it has one already. Other changes keep the text in the description.
                var closing = status is TicketStatuses.Resolved or TicketStatuses.Closed;
                if (!closing || !Heimdall.Infrastructure.Services.ClosingNotes.TicketClosingNoteRules.ApplyFreeTextOnly(ticket, notes, changedBy, DateTimeOffset.UtcNow))
                {
                    ticket.Description = $"{ticket.Description}\n[Status Updated to {status}]: {notes}";
                }
                await _ticketRepository.UpdateAsync(ticket);
            }
        }
        catch (Heimdall.Infrastructure.Repositories.TicketClosureBlockedException ex)
        {
            // Closure gate: the script cannot close a ticket whose blocking linked tasks are open.
            _logger.LogInformation("Lua status change of ticket {TicketId} to {Status} refused: {Reason}", ticketId, status, ex.Message);
            await _context.Entry(ticket).ReloadAsync(cancellationToken);
            return false;
        }
        await NotifyAsync(n => n.StatusChangedAsync(ticket, status, cancellationToken), ticket.Id);
        return true;
    }

    /// <summary>Sends a saved ticket change to open clients; a failure is logged and never undoes the saved change.</summary>
    private async Task NotifyAsync(Func<ITicketChangeNotifier, Task> notify, Guid ticketId)
    {
        if (_ticketChanges == null) return;
        try
        {
            await notify(_ticketChanges);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lua change of ticket {TicketId} saved but not broadcast", ticketId);
        }
    }

    public async Task<bool> EscalateTicketAsync(Guid ticketId, string reason, string escalatedBy, string? target = null, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason)) return false;
        // Like the other ticket writes: a confined run only escalates tickets of its target stations (with or without a
        // run-as user), and an identity needs tickets.write for the ticket's organisation.
        var visible = await _context.MaintenanceTickets.AsNoTracking()
            .Where(t => t.Id == ticketId).Select(t => new { t.MachineId, t.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
        if (visible == null) return false;
        if (OutsideTargets(visible.MachineId, "tickets.escalate")) return false;
        if (Denied(LuaAccessRights.TicketsWrite, visible.OrganizationId, "tickets.escalate")) return false;
        // One matrix level up (or the level of a legacy keyword target); a free-text target becomes an external
        // escalation target. The history records the script as the source.
        var escalated = await new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context)
            .EscalateAsync(ticketId, null, reason, escalatedBy, legacyTarget: target, source: TicketEscalationSources.Lua, cancellationToken: cancellationToken);
        if (escalated == null) return false;
        await NotifyAsync(n => n.UpdatedAsync(escalated, cancellationToken), ticketId);
        return true;
    }

    // --- DRY-RUN ACCESS CHECK ---

    /// <summary>
    /// The access checks of the writes above, without the write (<see cref="ILuaWriteAccessCheck"/>): a dry run records a
    /// write this run's access would refuse as failing, with the refusal. Lookups go through the same tenant-filtered
    /// context and confinement as the writes; a target that does not exist is not a refusal (the dry run checks that itself).
    /// </summary>
    public async Task<string?> WriteRefusalAsync(LuaWriteCheck write, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(write);
        var before = _access?.Refusals.Count ?? 0;
        var refused = write.Operation switch
        {
            "machines.update_status" or "machines.set_property" => await MachineWriteRefusedAsync(write.Target, write.Operation, cancellationToken),
            "groupings.add_member" or "groupings.remove_member" => await GroupWriteRefusedAsync(write, cancellationToken),
            "telemetry.emit" => !string.IsNullOrWhiteSpace(write.Target) && await TelemetryKeyAsync(write.Target, cancellationToken) == null,
            "tickets.create" => OutsideTargets(write.MachineId, "tickets.create") || Denied(LuaAccessRights.TicketsWrite, ScopeOrganization, "tickets.create"),
            "tickets.update_status" or "tickets.escalate" => await TicketWriteRefusedAsync(write.Target, write.Operation, cancellationToken),
            _ when write.Operation.StartsWith("tasks.", StringComparison.Ordinal) =>
                _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, write.Operation),
            _ => false
        };
        if (!refused) return null;
        if (_access != null && _access.Refusals.Count > before) return _access.Refusals[^1];
        return write.Operation switch
        {
            "telemetry.emit" => $"telemetry.emit refused: station '{write.Target}' is not visible to this run",
            _ when write.Operation.StartsWith("tasks.", StringComparison.Ordinal) && _taskBoard == null => $"{write.Operation} refused: this host has no task board",
            _ => $"{write.Operation} refused by the run's access"
        };
    }

    private async Task<bool> MachineWriteRefusedAsync(string? machineId, string operation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(machineId)) return false;
        var machine = await FindMachineAsync(machineId, cancellationToken);
        if (machine == null) return false;
        return OutsideTargets(machine.Id, operation) || Denied(LuaAccessRights.MachinesWrite, machine.OrganizationId, operation);
    }

    private async Task<bool> GroupWriteRefusedAsync(LuaWriteCheck write, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(write.Target)) return false;
        var action = write.Operation["groupings.".Length..];
        if (IsMachineGroup(write.GroupType))
        {
            var group = await ResolveMachineGroupAsync(write.Target, cancellationToken);
            if (group == null) return false;
            if (!string.IsNullOrWhiteSpace(write.Member) && await FindMachineAsync(write.Member, cancellationToken) is { } machine
                && OutsideTargets(machine.Id, $"groupings.{action}"))
            {
                return true;
            }
            return RefuseOrganizationGroupWrite(group, action);
        }
        if (IsUserGroup(write.GroupType))
        {
            var group = await ResolvePersonnelGroupAsync(write.Target, cancellationToken);
            return group != null && Denied(LuaAccessRights.PersonnelGroupsWrite, group.OrganizationId, write.Operation);
        }
        return false;
    }

    private async Task<bool> TicketWriteRefusedAsync(string? ticketId, string operation, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(ticketId, out var id)) return false;
        var ticket = await _context.MaintenanceTickets.AsNoTracking()
            .Where(t => t.Id == id).Select(t => new { t.MachineId, t.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
        if (ticket == null) return false;
        var action = operation == "tickets.update_status" ? "tickets.set_status" : operation;
        return OutsideTargets(ticket.MachineId, action) || Denied(LuaAccessRights.TicketsWrite, ticket.OrganizationId, action);
    }

    // --- TASKS --- (the host's task board service, in this context's tenant scope)
    public Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default) =>
        _taskBoard?.ListTasksAsync(filter, cancellationToken) ?? Task.FromResult<IReadOnlyList<LuaTask>>(Array.Empty<LuaTask>());

    public Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        _taskBoard?.GetTaskAsync(idOrKey, cancellationToken) ?? Task.FromResult<LuaTask?>(null);

    // Task writes land in the run's scope (the write scope refuses others), so that is the organisation checked.
    public Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.create")
            ? Task.FromResult<LuaTask?>(null) : _taskBoard.CreateTaskAsync(draft, cancellationToken);

    public Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.update")
            ? Task.FromResult<LuaTask?>(null) : _taskBoard.UpdateTaskAsync(idOrKey, changes, cancellationToken);

    public Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.move")
            ? Task.FromResult<LuaTask?>(null) : _taskBoard.MoveTaskAsync(idOrKey, status, cancellationToken);

    public Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default) =>
        _taskBoard?.ListTaskLinksAsync(ticketIdOrNumber, cancellationToken) ?? Task.FromResult<IReadOnlyList<TicketTaskLink>?>(null);

    public Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.link")
            ? Task.FromResult<TicketTaskLink?>(null) : _taskBoard.LinkTaskAsync(ticketIdOrNumber, taskIdOrKey, blocksClosure, cancellationToken);

    public Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.block")
            ? Task.FromResult<LuaTask?>(null) : _taskBoard.AddBlockerAsync(idOrKey, blockerIdOrKey, cancellationToken);

    public Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.unblock")
            ? Task.FromResult<LuaTask?>(null) : _taskBoard.RemoveBlockerAsync(idOrKey, blockerIdOrKey, cancellationToken);

    public Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        _taskBoard?.ListBlockersAsync(idOrKey, cancellationToken) ?? Task.FromResult<IReadOnlyList<TaskBoardTaskRef>?>(null);

    public Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        _taskBoard?.ListCommentsAsync(idOrKey, cancellationToken) ?? Task.FromResult<IReadOnlyList<LuaTaskComment>?>(null);

    public Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default) =>
        _taskBoard == null || Denied(LuaAccessRights.TasksWrite, ScopeOrganization, "tasks.comment")
            ? Task.FromResult<LuaTaskComment?>(null) : _taskBoard.AddCommentAsync(idOrKey, body, cancellationToken);

    public Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default) =>
        _taskBoard?.ResolveMentionAsync(kind, id, cancellationToken) ?? Task.FromResult<string?>(null);

    public Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default) =>
        _taskBoard?.OverviewAsync(request, cancellationToken) ?? Task.FromResult<TaskBoardOverview?>(null);

    // --- ESCALATIONS (read-only) ---
    public async Task<Heimdall.Shared.Escalations.TicketEscalationState?> GetTicketEscalationAsync(Guid ticketId, CancellationToken cancellationToken = default) =>
        await new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context).GetTicketStateAsync(ticketId, cancellationToken);

    public async Task<Heimdall.Shared.Escalations.EscalationMatrixSnapshot> GetEscalationMatrixAsync(CancellationToken cancellationToken = default)
    {
        // The script's scope (no organisation, or the sentinel of a user without one: the platform default).
        var scope = _context.CurrentOrganizationId;
        var key = scope == null || scope == NoOrganizationScope ? Heimdall.Infrastructure.Services.Escalations.TicketEscalationService.PlatformKey : scope;
        var document = await new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context).GetMatrixAsync(key, cancellationToken);
        return new Heimdall.Shared.Escalations.EscalationMatrixSnapshot(document.Definition, document.Version, document.Inherited);
    }
    // --- END ESCALATIONS ---
}
