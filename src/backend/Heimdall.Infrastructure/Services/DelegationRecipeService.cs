namespace Heimdall.Infrastructure.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;

/// <summary>
/// Delegation recipes and who answers for a machine. Split by responsibility: recipe and binding CRUD
/// (this file), personnel resolution (<c>.Resolution.cs</c>) and machine/user dedications (<c>.Dedications.cs</c>).
/// </summary>
public partial class DelegationRecipeService : IDelegationRecipeService
{
    private readonly AppDbContext _context;

    public DelegationRecipeService(AppDbContext context)
    {
        _context = context;
    }

    public async Task<List<DelegationRecipeDto>> GetRecipesForMachineAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        var bindings = await _context.MachineDelegationBindings
            .AsNoTracking()
            .Include(b => b.DelegationRecipe)
                .ThenInclude(r => r!.PrimaryPersonnelGroup)
            .Include(b => b.DelegationRecipe)
                .ThenInclude(r => r!.EscalationGroup)
            .Include(b => b.DelegationRecipe)
                .ThenInclude(r => r!.MaintenanceGroups)
                    .ThenInclude(mg => mg.MaintenanceGroup)
            .Include(b => b.DelegationRecipe)
                .ThenInclude(r => r!.MachineGroups)
                    .ThenInclude(mg => mg.MachineGroup)
            .Where(b => b.MachineId == machineId && b.IsActive)
            .ToListAsync(cancellationToken);

        return bindings
            .Where(b => b.DelegationRecipe != null)
            .Select(b => MapToDto(b.DelegationRecipe!))
            .ToList();
    }

    public async Task<List<DelegationRecipeDto>> GetRecipesForMachineAsync(string machineIdentifier, CancellationToken cancellationToken = default)
    {
        if (Guid.TryParse(machineIdentifier, out var g))
            return await GetRecipesForMachineAsync(g, cancellationToken);

        var mach = await _context.Machines.FirstOrDefaultAsync(m => m.CustomIdentifier == machineIdentifier || m.Name == machineIdentifier, cancellationToken);
        if (mach != null)
            return await GetRecipesForMachineAsync(mach.Id, cancellationToken);

        return new List<DelegationRecipeDto>();
    }

    public async Task<List<DelegationRecipeDto>> GetRecipesApplicableToMachineAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        var machine = await _context.Machines.FirstOrDefaultAsync(m => m.Id == machineId, cancellationToken);
        if (machine == null) return new();

        var groupIds = new HashSet<Guid>();
        if (machine.SubLineGroupId.HasValue) groupIds.Add(machine.SubLineGroupId.Value);
        if (machine.LineGroupId.HasValue) groupIds.Add(machine.LineGroupId.Value);
        if (machine.ProjectGroupId.HasValue) groupIds.Add(machine.ProjectGroupId.Value);
        if (machine.BusinessUnitGroupId.HasValue) groupIds.Add(machine.BusinessUnitGroupId.Value);

        var directRecipes = await GetRecipesForMachineAsync(machineId, cancellationToken);

        var groupRecipes = await _context.DelegationRecipes
            .AsNoTracking()
            .Include(r => r.PrimaryPersonnelGroup)
            .Include(r => r.EscalationGroup)
            .Include(r => r.MaintenanceGroups).ThenInclude(mg => mg.MaintenanceGroup)
            .Include(r => r.MachineGroups).ThenInclude(mg => mg.MachineGroup)
            .Where(r => r.IsActive && r.MachineGroups.Any(mg => groupIds.Contains(mg.MachineGroupId)))
            .ToListAsync(cancellationToken);

        var dtos = directRecipes;
        foreach (var gr in groupRecipes)
        {
            if (!dtos.Any(d => d.Id == gr.Id))
                dtos.Add(MapToDto(gr));
        }

        return dtos;
    }

    public async Task<DelegationRecipeDto?> GetRecipeByIdAsync(Guid recipeId, CancellationToken cancellationToken = default)
    {
        var recipe = await _context.DelegationRecipes
            .AsNoTracking()
            .Include(r => r.PrimaryPersonnelGroup)
            .Include(r => r.EscalationGroup)
            .Include(r => r.MaintenanceGroups).ThenInclude(mg => mg.MaintenanceGroup)
            .Include(r => r.MachineGroups).ThenInclude(mg => mg.MachineGroup)
            .FirstOrDefaultAsync(r => r.Id == recipeId, cancellationToken);

        return recipe == null ? null : MapToDto(recipe);
    }

    public async Task<List<DelegationRecipeDto>> GetAllRecipesAsync(CancellationToken cancellationToken = default)
    {
        var list = await _context.DelegationRecipes
            .AsNoTracking()
            .Include(r => r.PrimaryPersonnelGroup)
            .Include(r => r.EscalationGroup)
            .Include(r => r.MaintenanceGroups).ThenInclude(mg => mg.MaintenanceGroup)
            .Include(r => r.MachineGroups).ThenInclude(mg => mg.MachineGroup)
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken);

        return list.Select(MapToDto).ToList();
    }

    public async Task<DelegationRecipeDto> CreateOrUpdateRecipeAsync(DelegationRecipeDto dto, CancellationToken cancellationToken = default)
    {
        DelegationRecipe? entity = null;
        if (dto.Id != Guid.Empty)
        {
            entity = await _context.DelegationRecipes
                .Include(r => r.MaintenanceGroups)
                .Include(r => r.MachineGroups)
                .FirstOrDefaultAsync(r => r.Id == dto.Id, cancellationToken);
        }

        if (entity == null)
        {
            // Server-assigned id and owner: a tenant's recipe belongs to its organisation.
            entity = new DelegationRecipe
            {
                Id = Guid.NewGuid(),
                OrganizationId = TenantWriteScope.OwnerForNewRow(_context, dto.OrganizationId),
                CreatedAt = DateTimeOffset.UtcNow
            };
            _context.DelegationRecipes.Add(entity);
        }
        else
        {
            TenantWriteScope.EnsureMayChange(_context, entity.OrganizationId);
        }

        await EnsureGroupsVisibleAsync(dto, cancellationToken);
        await EnsureUsersOfOrganizationAsync(entity.OrganizationId, cancellationToken, dto.PrimaryUserId, dto.OnCallFallbackUserId);

        entity.Name = dto.Name;
        entity.Description = dto.Description;
        entity.Discipline = dto.Discipline;
        entity.TriggerEventCategory = dto.TriggerEventCategory;
        entity.AllowedSchedules = dto.AllowedSchedules;
        entity.RequiredSkillIdsJson = JsonSerializer.Serialize(dto.RequiredSkillIds);
        entity.RequiredSkillCodesJson = JsonSerializer.Serialize(dto.RequiredSkillCodes);
        entity.PrimaryPersonnelGroupId = dto.PrimaryPersonnelGroupId ?? (dto.MaintenanceGroupIds.Count > 0 ? dto.MaintenanceGroupIds[0] : null);
        entity.PrimaryUserId = dto.PrimaryUserId;
        entity.PrimaryUserName = dto.PrimaryUserName;
        entity.OnCallFallbackUserId = dto.OnCallFallbackUserId;
        entity.OnCallFallbackUserName = dto.OnCallFallbackUserName;
        entity.EscalationGroupId = dto.EscalationGroupId;
        entity.EscalationTimeoutMinutes = dto.EscalationTimeoutMinutes;
        entity.IsActive = dto.IsActive;
        entity.Technology = dto.Technology;
        entity.IsTechnologyPrimary = dto.IsTechnologyPrimary;
        entity.IsCompleteMachineDedication = dto.IsCompleteMachineDedication;
        entity.MaintenanceGroupIdsJson = JsonSerializer.Serialize(dto.MaintenanceGroupIds);
        entity.MachineGroupIdsJson = JsonSerializer.Serialize(dto.MachineGroupIds);
        entity.UpdatedAt = DateTimeOffset.UtcNow;

        // Synchronize junction records for maintenance groups
        if (dto.MaintenanceGroupIds != null)
        {
            var existingMgIds = entity.MaintenanceGroups.Select(mg => mg.MaintenanceGroupId).ToList();
            var toAdd = dto.MaintenanceGroupIds.Where(id => !existingMgIds.Contains(id)).ToList();
            var toRemove = entity.MaintenanceGroups.Where(mg => !dto.MaintenanceGroupIds.Contains(mg.MaintenanceGroupId)).ToList();

            foreach (var r in toRemove) _context.DelegationMaintenanceGroups.Remove(r);
            foreach (var id in toAdd)
            {
                entity.MaintenanceGroups.Add(new DelegationMaintenanceGroup
                {
                    Id = Guid.NewGuid(),
                    DelegationRecipeId = entity.Id,
                    MaintenanceGroupId = id,
                    AssignedAt = DateTimeOffset.UtcNow
                });
            }
        }

        // Synchronize junction records for machine groups
        if (dto.MachineGroupIds != null)
        {
            var existingMgIds = entity.MachineGroups.Select(mg => mg.MachineGroupId).ToList();
            var toAdd = dto.MachineGroupIds.Where(id => !existingMgIds.Contains(id)).ToList();
            var toRemove = entity.MachineGroups.Where(mg => !dto.MachineGroupIds.Contains(mg.MachineGroupId)).ToList();

            foreach (var r in toRemove) _context.DelegationMachineGroups.Remove(r);
            foreach (var id in toAdd)
            {
                entity.MachineGroups.Add(new DelegationMachineGroup
                {
                    Id = Guid.NewGuid(),
                    DelegationRecipeId = entity.Id,
                    MachineGroupId = id,
                    AssignedAt = DateTimeOffset.UtcNow
                });
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        dto.Id = entity.Id;
        return dto;
    }

    public async Task<MachineDelegationBindingDto> BindRecipeToMachineAsync(
        Guid machineId,
        Guid recipeId,
        DelegationDiscipline discipline,
        CancellationToken cancellationToken = default)
    {
        var machine = await _context.Machines.AsNoTracking().Where(m => m.Id == machineId).Select(m => new { m.OrganizationId }).FirstOrDefaultAsync(cancellationToken)
            ?? throw new KeyNotFoundException($"Machine '{machineId}' was not found.");
        // Bindings carry no organisation of their own: one of a global machine is shared by every tenant (review r9 C-7).
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);

        var recipe = await _context.DelegationRecipes.AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == recipeId, cancellationToken)
            ?? throw new KeyNotFoundException($"Delegation recipe '{recipeId}' was not found.");
        // A machine follows its own organisation's or a global recipe, never another organisation's.
        if (recipe.OrganizationId != null && recipe.OrganizationId != machine.OrganizationId)
            throw new ArgumentException("The recipe belongs to another organisation than the machine.");

        var existing = await _context.MachineDelegationBindings
            .FirstOrDefaultAsync(b => b.MachineId == machineId && b.DelegationRecipeId == recipeId && b.Discipline == discipline, cancellationToken);

        if (existing != null)
        {
            existing.IsActive = true;
            await _context.SaveChangesAsync(cancellationToken);
            return new MachineDelegationBindingDto
            {
                Id = existing.Id,
                MachineId = existing.MachineId,
                DelegationRecipeId = existing.DelegationRecipeId,
                DelegationRecipeName = recipe.Name,
                Discipline = existing.Discipline,
                IsActive = existing.IsActive
            };
        }

        var binding = new MachineDelegationBinding
        {
            Id = Guid.NewGuid(),
            MachineId = machineId,
            DelegationRecipeId = recipeId,
            Discipline = discipline,
            IsActive = true,
            BoundAt = DateTimeOffset.UtcNow
        };

        _context.MachineDelegationBindings.Add(binding);
        await _context.SaveChangesAsync(cancellationToken);

        return new MachineDelegationBindingDto
        {
            Id = binding.Id,
            MachineId = binding.MachineId,
            DelegationRecipeId = binding.DelegationRecipeId,
            DelegationRecipeName = recipe.Name,
            Discipline = binding.Discipline,
            IsActive = binding.IsActive
        };
    }

    public async Task<bool> DeleteRecipeAsync(Guid recipeId, CancellationToken cancellationToken = default)
    {
        var recipe = await _context.DelegationRecipes.FirstOrDefaultAsync(r => r.Id == recipeId, cancellationToken);
        if (recipe == null) return false;
        TenantWriteScope.EnsureMayChange(_context, recipe.OrganizationId);

        // Remove dependents explicitly instead of relying on provider-specific cascade behaviour.
        _context.MachineDelegationBindings.RemoveRange(
            await _context.MachineDelegationBindings.Where(b => b.DelegationRecipeId == recipeId).ToListAsync(cancellationToken));
        _context.DelegationMaintenanceGroups.RemoveRange(
            await _context.DelegationMaintenanceGroups.Where(j => j.DelegationRecipeId == recipeId).ToListAsync(cancellationToken));
        _context.DelegationMachineGroups.RemoveRange(
            await _context.DelegationMachineGroups.Where(j => j.DelegationRecipeId == recipeId).ToListAsync(cancellationToken));
        _context.DelegationRecipes.Remove(recipe);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<PersonnelGroupDeleteResult> DeletePersonnelGroupAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        var group = await _context.PersonnelGroups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group != null) TenantWriteScope.EnsureMayChange(_context, group.OrganizationId);
        if (group == null) return PersonnelGroupDeleteResult.NotFound;

        var idText = groupId.ToString();
        // The team's own dedications-board recipes go with it; any other recipe naming it blocks the delete.
        var boardRecipes = await BoardRecipesOnlyForTeamAsync(groupId, cancellationToken);
        var inUse =
            await _context.DelegationRecipes.AnyAsync(r =>
                !boardRecipes.Contains(r.Id) && (
                r.PrimaryPersonnelGroupId == groupId ||
                r.EscalationGroupId == groupId ||
                r.MaintenanceGroupIdsJson.Contains(idText)), cancellationToken) ||
            await _context.DelegationMaintenanceGroups.AnyAsync(j => j.MaintenanceGroupId == groupId && !boardRecipes.Contains(j.DelegationRecipeId), cancellationToken);
        if (inUse) return PersonnelGroupDeleteResult.InUse;
        foreach (var recipeId in boardRecipes) await DeleteRecipeAsync(recipeId, cancellationToken);

        _context.PersonnelGroupMembers.RemoveRange(
            await _context.PersonnelGroupMembers.Where(m => m.PersonnelGroupId == groupId).ToListAsync(cancellationToken));
        _context.PersonnelGroups.Remove(group);
        await _context.SaveChangesAsync(cancellationToken);
        return PersonnelGroupDeleteResult.Deleted;
    }

    public async Task<bool> UnbindRecipeFromMachineAsync(Guid bindingId, CancellationToken cancellationToken = default)
    {
        // Bindings carry no organization: one of a machine outside the caller's tenant scope does not exist for it.
        var binding = await _context.MachineDelegationBindings
            .FirstOrDefaultAsync(b => b.Id == bindingId && _context.Machines.Any(m => m.Id == b.MachineId), cancellationToken);
        if (binding == null) return false;
        TenantWriteScope.EnsureMayChange(_context,
            await _context.Machines.AsNoTracking().Where(m => m.Id == binding.MachineId).Select(m => m.OrganizationId).FirstOrDefaultAsync(cancellationToken));

        _context.MachineDelegationBindings.Remove(binding);
        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>Reads a stored JSON list column; a missing or unreadable value is an empty list.</summary>
    private static List<T> DeserializeListOrEmpty<T>(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<T>>(json) ?? new();
        }
        catch (JsonException)
        {
            // Legacy or hand-edited rows: an unreadable list behaves like an unset one.
            return new();
        }
    }

    /// <summary>
    /// The users a recipe names (primary and on-call fallback) must exist and, for an organisation's recipe, be members
    /// of that organisation (review r9 C-7); anything else is an <see cref="ArgumentException"/>.
    /// </summary>
    private async Task EnsureUsersOfOrganizationAsync(string? organizationId, CancellationToken cancellationToken, params string?[] userIds)
    {
        foreach (var id in userIds.Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u!.Trim()).Distinct())
        {
            var known = string.IsNullOrEmpty(organizationId)
                ? await _context.AuthUsers.AsNoTracking().AnyAsync(u => u.Id == id, cancellationToken)
                : await _context.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == id && m.OrganizationId == organizationId, cancellationToken);
            if (!known) throw new ArgumentException($"User '{id}' is not a user of the recipe's organisation.");
        }
    }

    /// <summary>
    /// A recipe may reference only personnel groups and machine groups the caller can see (its own
    /// organisation's or global ones); anything else is an <see cref="ArgumentException"/>.
    /// </summary>
    private async Task EnsureGroupsVisibleAsync(DelegationRecipeDto dto, CancellationToken cancellationToken)
    {
        var personnel = new HashSet<Guid>(dto.MaintenanceGroupIds ?? new List<Guid>());
        if (dto.PrimaryPersonnelGroupId is { } primary) personnel.Add(primary);
        if (dto.EscalationGroupId is { } escalation) personnel.Add(escalation);
        if (personnel.Count > 0 && await _context.PersonnelGroups.CountAsync(g => personnel.Contains(g.Id), cancellationToken) != personnel.Count)
        {
            throw new ArgumentException("A referenced personnel group does not exist or belongs to another organisation.");
        }

        var machineGroups = new HashSet<Guid>(dto.MachineGroupIds ?? new List<Guid>());
        var scope = _context.CurrentOrganizationId;
        if (machineGroups.Count > 0 && await _context.MachineGroups.CountAsync(g => machineGroups.Contains(g.Id) &&
                (scope == null || g.OrganizationId == null || g.OrganizationId == scope), cancellationToken) != machineGroups.Count)
        {
            throw new ArgumentException("A referenced machine group does not exist or belongs to another organisation.");
        }
    }

    private static DelegationRecipeDto MapToDto(DelegationRecipe entity)
    {
        var skillIds = DeserializeListOrEmpty<Guid>(entity.RequiredSkillIdsJson);
        var skillCodes = DeserializeListOrEmpty<string>(entity.RequiredSkillCodesJson);
        var maintenanceGroupIds = DeserializeListOrEmpty<Guid>(entity.MaintenanceGroupIdsJson);
        var machineGroupIds = DeserializeListOrEmpty<Guid>(entity.MachineGroupIdsJson);

        // Also incorporate junction references if loaded
        if (entity.MaintenanceGroups != null && entity.MaintenanceGroups.Count > 0)
        {
            foreach (var mg in entity.MaintenanceGroups)
            {
                if (!maintenanceGroupIds.Contains(mg.MaintenanceGroupId))
                    maintenanceGroupIds.Add(mg.MaintenanceGroupId);
            }
        }
        else if (entity.PrimaryPersonnelGroupId.HasValue && !maintenanceGroupIds.Contains(entity.PrimaryPersonnelGroupId.Value))
        {
            maintenanceGroupIds.Insert(0, entity.PrimaryPersonnelGroupId.Value);
        }

        if (entity.MachineGroups != null && entity.MachineGroups.Count > 0)
        {
            foreach (var mg in entity.MachineGroups)
            {
                if (!machineGroupIds.Contains(mg.MachineGroupId))
                    machineGroupIds.Add(mg.MachineGroupId);
            }
        }

        var maintenanceGroupNames = entity.MaintenanceGroups?
            .Where(mg => mg.MaintenanceGroup != null)
            .Select(mg => mg.MaintenanceGroup!.Name)
            .ToList() ?? new List<string>();

        if (maintenanceGroupNames.Count == 0 && entity.PrimaryPersonnelGroup != null)
            maintenanceGroupNames.Add(entity.PrimaryPersonnelGroup.Name);

        var machineGroupNames = entity.MachineGroups?
            .Where(mg => mg.MachineGroup != null)
            .Select(mg => mg.MachineGroup!.Name)
            .ToList() ?? new List<string>();

        return new DelegationRecipeDto
        {
            Id = entity.Id,
            OrganizationId = entity.OrganizationId,
            Name = entity.Name,
            Description = entity.Description,
            Discipline = entity.Discipline,
            TriggerEventCategory = entity.TriggerEventCategory,
            AllowedSchedules = entity.AllowedSchedules,
            RequiredSkillIds = skillIds,
            RequiredSkillCodes = skillCodes,
            PrimaryPersonnelGroupId = entity.PrimaryPersonnelGroupId,
            PrimaryPersonnelGroupName = entity.PrimaryPersonnelGroup?.Name,
            PrimaryUserId = entity.PrimaryUserId,
            PrimaryUserName = entity.PrimaryUserName,
            OnCallFallbackUserId = entity.OnCallFallbackUserId,
            OnCallFallbackUserName = entity.OnCallFallbackUserName,
            EscalationGroupId = entity.EscalationGroupId,
            EscalationGroupName = entity.EscalationGroup?.Name,
            EscalationTimeoutMinutes = entity.EscalationTimeoutMinutes,
            IsActive = entity.IsActive,
            Technology = entity.Technology,
            IsTechnologyPrimary = entity.IsTechnologyPrimary,
            IsCompleteMachineDedication = entity.IsCompleteMachineDedication,
            MaintenanceGroupIds = maintenanceGroupIds,
            MaintenanceGroupNames = maintenanceGroupNames,
            MachineGroupIds = machineGroupIds,
            MachineGroupNames = machineGroupNames,
            CreatedAt = entity.CreatedAt
        };
    }

    private async Task<Machine?> FindMachineByIdentifierAsync(string machineIdentifier, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(machineIdentifier)) return null;

        Guid? targetGuid = Guid.TryParse(machineIdentifier, out var parsed) ? parsed : null;
        return await _context.Machines
            .Include(m => m.SubLineGroup)
            .Include(m => m.LineGroup)
            .Include(m => m.ProjectGroup)
            .Include(m => m.BusinessUnitGroup)
            .FirstOrDefaultAsync(m => (targetGuid.HasValue && m.Id == targetGuid.Value) ||
                                      m.CustomIdentifier == machineIdentifier ||
                                      m.Name == machineIdentifier, cancellationToken);
    }

    public static List<string> GetEffectiveTechnologies(Machine machine)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (machine.Technologies != null)
        {
            foreach (var t in machine.Technologies)
            {
                if (!string.IsNullOrWhiteSpace(t)) set.Add(t.Trim());
            }
        }

        // Most machines need Controls and Mechanical support
        set.Add("Controls");
        set.Add("Mechanical");

        var sig = $"{machine.Name} {machine.CustomIdentifier} {machine.MachineType}".ToLowerInvariant();
        if (sig.Contains("aoi") ||
            sig.Contains("vision") ||
            sig.Contains("inspection") ||
            sig.Contains("camera") ||
            sig.Contains("cognex") ||
            sig.Contains("optical") ||
            sig.Contains("scanner"))
        {
            set.Add("Vision");
        }
        if (sig.Contains("robot"))
        {
            set.Add("Robotics");
        }
        if (sig.Contains("laser"))
        {
            set.Add("Laser");
        }
        if (sig.Contains("weld"))
        {
            set.Add("Welding");
        }
        if (!string.IsNullOrWhiteSpace(machine.MachineType) && !set.Contains(machine.MachineType))
        {
            bool alreadyCovered = set.Any(t => machine.MachineType.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                                               t.Contains(machine.MachineType, StringComparison.OrdinalIgnoreCase));
            if (!alreadyCovered)
            {
                set.Add(machine.MachineType.Trim());
            }
        }

        return set.OrderBy(x => x).ToList();
    }
}
