using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Infrastructure.Repositories;

/// <summary>
/// Stations (machines). Every write applies the global-row rule (<see cref="TenantWriteScope.EnsureMayChange"/>): a
/// station without an organisation is visible to every organisation but changed only in the platform scope, and a
/// hierarchy change (parent, sub-station) needs write access to both ends. A refusal is a
/// <see cref="TenantWriteDeniedException"/> (403).
/// </summary>
public class StationRepository : IStationRepository
{
    /// <summary>Upper bound on parent-machine chain traversal (cells inside cells are at most a few levels deep).</summary>
    internal const int MaxMachineHierarchyDepth = 32;

    private readonly AppDbContext _context;

    public StationRepository(AppDbContext context)
    {
        _context = context;
    }

    public async Task<List<Machine>> GetAllAsync()
    {
        return await _context.Machines
            .Include(m => m.Controllers)
            .Include(m => m.ResponsibleTeams)
            .Include(m => m.SubMachines)
            .Include(m => m.ParentMachine)
            .Include(m => m.SubLineGroup)
            .Include(m => m.LineGroup)
            .Include(m => m.ProjectGroup)
            .Include(m => m.BusinessUnitGroup)
            .Include(m => m.Components)
                .ThenInclude(c => c.ComponentRecipe)
            .Include(m => m.DelegationBindings)
                .ThenInclude(b => b.DelegationRecipe)
            .AsSplitQuery()
            .ToListAsync();
    }

    public async Task<Machine?> GetByIdAsync(Guid id)
    {
        return await _context.Machines
            .Include(m => m.Controllers)
            .Include(m => m.ResponsibleTeams)
            .Include(m => m.SubMachines)
            .Include(m => m.ParentMachine)
            .Include(m => m.SubLineGroup)
            .Include(m => m.LineGroup)
            .Include(m => m.ProjectGroup)
            .Include(m => m.BusinessUnitGroup)
            .Include(m => m.Components)
                .ThenInclude(c => c.ComponentRecipe)
            .Include(m => m.Components)
                .ThenInclude(c => c.PartHistory)
            .Include(m => m.DelegationBindings)
                .ThenInclude(b => b.DelegationRecipe)
            .AsSplitQuery()
            .FirstOrDefaultAsync(m => m.Id == id);
    }

    public async Task<Machine> CreateAsync(Machine machine)
    {
        await EnsureGroupsUsableAsync(machine.OrganizationId, machine.SubLineGroupId, machine.LineGroupId, machine.ProjectGroupId, machine.BusinessUnitGroupId);
        _context.Machines.Add(machine);
        await _context.SaveChangesAsync();
        return machine;
    }

    public async Task<Machine?> UpdateAsync(
        Guid id,
        string? name,
        string? customIdentifier,
        string? pinnedObjectHandle,
        string? organizationId,
        List<Guid>? controllerIds,
        string? spoc = null,
        string? spocUserId = null,
        string? owner = null,
        string? ownerUserId = null,
        Guid? subLineGroupId = null,
        Guid? lineGroupId = null,
        Guid? projectGroupId = null,
        Guid? businessUnitGroupId = null,
        Guid? parentMachineId = null,
        int? subMachineIndex = null,
        string? cellType = null)
    {
        var machine = await _context.Machines
            .Include(m => m.Controllers)
            .Include(m => m.ResponsibleTeams)
            .Include(m => m.SubMachines)
            .FirstOrDefaultAsync(m => m.Id == id);

        if (machine == null) return null;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);

        if (!string.IsNullOrEmpty(name)) machine.Name = name;
        if (!string.IsNullOrEmpty(customIdentifier)) machine.CustomIdentifier = customIdentifier;
        // Absent (null) leaves the pin; an empty or blank handle unpins the station (the web app's Unpin sends ""),
        // like ControllerRepository.UpdateAsync does for client PCs.
        if (pinnedObjectHandle != null) machine.PinnedObjectHandle = string.IsNullOrWhiteSpace(pinnedObjectHandle) ? null : pinnedObjectHandle.Trim();
        if (!string.IsNullOrEmpty(organizationId)) machine.OrganizationId = organizationId;
        if (spoc != null) machine.Spoc = spoc;
        if (spocUserId != null) machine.SpocUserId = spocUserId;
        if (owner != null) machine.Owner = owner;
        if (ownerUserId != null) machine.OwnerUserId = ownerUserId;
        await EnsureGroupsUsableAsync(machine.OrganizationId, subLineGroupId, lineGroupId, projectGroupId, businessUnitGroupId);
        if (subLineGroupId.HasValue) machine.SubLineGroupId = subLineGroupId;
        if (lineGroupId.HasValue) machine.LineGroupId = lineGroupId;
        if (projectGroupId.HasValue) machine.ProjectGroupId = projectGroupId;
        if (businessUnitGroupId.HasValue) machine.BusinessUnitGroupId = businessUnitGroupId;
        if (parentMachineId.HasValue && parentMachineId != machine.ParentMachineId)
        {
            await EnsureValidParentAsync(machine.Id, parentMachineId.Value);
            // Placing a station inside a cell changes the cell too: a tenant does not add to a shared one.
            await EnsureMayChangeStationAsync(parentMachineId.Value);
            machine.ParentMachineId = parentMachineId;
        }
        if (subMachineIndex.HasValue) machine.SubMachineIndex = subMachineIndex;
        if (cellType != null) machine.CellType = cellType;

        if (controllerIds != null)
        {
            // A binding belongs to both ends: a client PC the caller may not change (a shared, organisation-less one for a
            // tenant) is neither bound nor unbound here, so a shared kiosk never starts serving a tenant's station.
            // Unchanged bindings stay as they are; unknown or invisible ids are ignored as before.
            var wanted = controllerIds.ToHashSet();
            foreach (var bound in machine.Controllers.Where(pc => !wanted.Contains(pc.Id)).ToList())
            {
                TenantWriteScope.EnsureMayChange(_context, bound.OrganizationId);
                machine.Controllers.Remove(bound);
            }
            foreach (var pcId in wanted.Where(id => machine.Controllers.All(pc => pc.Id != id)))
            {
                var existingPc = await _context.ClientPcs.FindAsync(pcId);
                if (existingPc == null) continue;
                TenantWriteScope.EnsureMayChange(_context, existingPc.OrganizationId);
                machine.Controllers.Add(existingPc);
            }
        }

        await _context.SaveChangesAsync();
        return machine;
    }

    public async Task<Machine?> UpdateStatusAsync(Guid id, string status)
    {
        var machine = await _context.Machines.FindAsync(id);
        if (machine == null) return null;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);
        machine.Status = status;
        await _context.SaveChangesAsync();
        return machine;
    }

    public async Task<Machine?> DecommissionAsync(Guid id, string reason, string targetDisposition, string partsHandling, DateTimeOffset? date)
    {
        var machine = await _context.Machines.FindAsync(id);
        if (machine == null) return null;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);
        machine.Status = targetDisposition == "dismantled" ? "dismantled" : "decommissioned";
        machine.DecommissionReason = reason;
        machine.DecommissionDate = date ?? DateTimeOffset.UtcNow;
        machine.DecommissionDisposition = partsHandling;
        await _context.SaveChangesAsync();
        return machine;
    }

    public async Task<bool> DeleteAsync(Guid id)
    {
        var machine = await _context.Machines.FindAsync(id);
        if (machine == null) return false;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);
        _context.Machines.Remove(machine);
        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<int> GetCountAsync()
    {
        return await _context.Machines.CountAsync();
    }

    public async Task<List<Machine>> GetSubMachinesAsync(Guid parentMachineId)
    {
        return await _context.Machines
            .Include(m => m.Controllers)
            .Include(m => m.ResponsibleTeams)
            .Where(m => m.ParentMachineId == parentMachineId)
            .OrderBy(m => m.SubMachineIndex ?? int.MaxValue)
            .ThenBy(m => m.Name)
            .ToListAsync();
    }

    public async Task<Machine?> AddSubMachineAsync(Guid parentMachineId, Machine subMachine)
    {
        var parent = await _context.Machines.FindAsync(parentMachineId);
        if (parent == null) return null;
        // The sub-station takes the parent's organisation: a tenant adds none to a shared station.
        TenantWriteScope.EnsureMayChange(_context, parent.OrganizationId);

        // The request body is bound to the entity type, so copy only the descriptive scalars.
        // Identity, tenant, hierarchy links and navigation graphs (controllers, components,
        // bindings, tickets, ...) must never be taken from the client.
        var created = new Machine
        {
            Id = Guid.NewGuid(),
            Name = subMachine.Name,
            DisplayName = subMachine.DisplayName,
            CustomIdentifier = subMachine.CustomIdentifier,
            Barcode = subMachine.Barcode,
            SerialNumber = subMachine.SerialNumber,
            MachineType = subMachine.MachineType,
            Technologies = subMachine.Technologies ?? new List<string>(),
            Criticality = subMachine.Criticality,
            Spoc = subMachine.Spoc,
            SpocUserId = subMachine.SpocUserId,
            Owner = subMachine.Owner,
            OwnerUserId = subMachine.OwnerUserId,
            SubMachineIndex = subMachine.SubMachineIndex,
            CellType = subMachine.CellType,
            PreferredTechnicianId = subMachine.PreferredTechnicianId,
            PreferredTechnicianName = subMachine.PreferredTechnicianName,
            Status = "active",
            ParentMachineId = parent.Id,
            OrganizationId = parent.OrganizationId,
            GroupId = parent.GroupId,
            LineGroupId = parent.LineGroupId,
            SubLineGroupId = parent.SubLineGroupId,
            ProjectGroupId = parent.ProjectGroupId,
            BusinessUnitGroupId = parent.BusinessUnitGroupId,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _context.Machines.Add(created);
        await _context.SaveChangesAsync();
        return created;
    }

    /// <summary>
    /// A tenant places a station only in machine groups of the station's organisation or global ones (security review r9
    /// B-7: machine groups have no query filter, so another organisation's line was accepted and the station showed up in
    /// that organisation's tree). <see cref="InvalidOperationException"/> (400) for an unknown or foreign group.
    /// </summary>
    private async Task EnsureGroupsUsableAsync(string? stationOrganizationId, params Guid?[] groupIds)
    {
        if (_context.CurrentOrganizationId == null) return;
        foreach (var id in groupIds.Where(g => g.HasValue).Select(g => g!.Value).Distinct())
        {
            var group = await _context.MachineGroups.AsNoTracking().Where(g => g.Id == id).Select(g => new { g.OrganizationId }).FirstOrDefaultAsync();
            if (group == null) throw new InvalidOperationException($"Machine group '{id}' was not found.");
            if (group.OrganizationId != null && group.OrganizationId != stationOrganizationId)
                throw new InvalidOperationException($"Machine group '{id}' belongs to another organisation.");
        }
    }

    /// <summary>The global-row rule for a station that is not loaded (a missing one is the caller's own error to report).</summary>
    private async Task EnsureMayChangeStationAsync(Guid stationId)
    {
        var station = await _context.Machines.Where(m => m.Id == stationId).Select(m => new { m.OrganizationId }).FirstOrDefaultAsync();
        if (station != null) TenantWriteScope.EnsureMayChange(_context, station.OrganizationId);
    }

    /// <summary>
    /// Rejects parent assignments that reference a missing machine, the machine itself, or one of its
    /// descendants (which would create a cycle in the cell/roundtable hierarchy).
    /// </summary>
    private async Task EnsureValidParentAsync(Guid machineId, Guid parentMachineId)
    {
        if (parentMachineId == machineId)
            throw new InvalidOperationException("A machine cannot be its own parent.");

        Guid? cursor = parentMachineId;
        var visited = new HashSet<Guid>();
        var first = true;
        while (cursor.HasValue)
        {
            if (cursor.Value == machineId)
                throw new InvalidOperationException("Assigning this parent would create a cycle in the machine hierarchy.");
            if (!visited.Add(cursor.Value) || visited.Count > MaxMachineHierarchyDepth)
                throw new InvalidOperationException("The machine hierarchy is too deep or already contains a cycle.");

            var current = cursor.Value;
            var next = await _context.Machines
                .Where(m => m.Id == current)
                .Select(m => new { m.ParentMachineId })
                .FirstOrDefaultAsync();
            if (next == null)
            {
                if (first) throw new InvalidOperationException($"Parent machine '{parentMachineId}' was not found.");
                break;
            }
            first = false;
            cursor = next.ParentMachineId;
        }
    }

    public async Task<bool> RemoveSubMachineAsync(Guid parentMachineId, Guid subMachineId)
    {
        var subMachine = await _context.Machines.FirstOrDefaultAsync(m => m.Id == subMachineId && m.ParentMachineId == parentMachineId);
        if (subMachine == null) return false;
        // Detaching changes both stations.
        TenantWriteScope.EnsureMayChange(_context, subMachine.OrganizationId);
        await EnsureMayChangeStationAsync(parentMachineId);

        subMachine.ParentMachineId = null;
        subMachine.SubMachineIndex = null;
        await _context.SaveChangesAsync();
        return true;
    }
}
