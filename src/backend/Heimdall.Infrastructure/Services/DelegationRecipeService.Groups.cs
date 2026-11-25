namespace Heimdall.Infrastructure.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;

// Grouping views: personnel group detail and membership, and dedications of teams / technicians to machine groups.
public partial class DelegationRecipeService
{
    public async Task<List<PersonnelGroupDto>> GetPersonnelGroupsAsync(CancellationToken cancellationToken = default)
    {
        var groups = await _context.PersonnelGroups
            .AsNoTracking()
            .Include(g => g.Members)
            .OrderBy(g => g.Name)
            .ToListAsync(cancellationToken);

        var users = await UserDirectoryAsync(groups.SelectMany(g => g.Members.Select(m => m.UserId)), cancellationToken);
        return groups.Select(g => MapGroup(g, users, new PersonnelGroupDto())).ToList();
    }

    public async Task<PersonnelGroupDetailDto?> GetPersonnelGroupDetailAsync(Guid groupId, CancellationToken cancellationToken = default)
    {
        var group = await _context.PersonnelGroups
            .AsNoTracking()
            .Include(g => g.Members)
            .FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group == null) return null;

        var users = await UserDirectoryAsync(group.Members.Select(m => m.UserId), cancellationToken);
        var dto = MapGroup(group, users, new PersonnelGroupDetailDto());
        dto.CreatedAt = group.CreatedAt;

        var idText = groupId.ToString();
        var recipes = await _context.DelegationRecipes
            .AsNoTracking()
            .Include(r => r.MaintenanceGroups)
            .Include(r => r.MachineGroups)
            .Where(r => r.PrimaryPersonnelGroupId == groupId ||
                        r.EscalationGroupId == groupId ||
                        r.MaintenanceGroupIdsJson.Contains(idText) ||
                        r.MaintenanceGroups.Any(mg => mg.MaintenanceGroupId == groupId))
            .OrderBy(r => r.Name)
            .ToListAsync(cancellationToken);

        var machineGroupIds = recipes.SelectMany(RecipeMachineGroupIds).Distinct().ToList();
        var machineGroups = await _context.MachineGroups
            .AsNoTracking()
            .Where(g => machineGroupIds.Contains(g.Id))
            .ToDictionaryAsync(g => g.Id, cancellationToken);

        foreach (var recipe in recipes)
        {
            var role = recipe.PrimaryPersonnelGroupId == groupId ? "primary"
                : RecipePersonnelGroupIds(recipe).Contains(groupId) ? "maintenance"
                : "escalation";
            dto.RecipeDedications.Add(new PersonnelGroupRecipeDedicationDto
            {
                RecipeId = recipe.Id,
                RecipeName = recipe.Name,
                Discipline = recipe.Discipline,
                IsActive = recipe.IsActive,
                Role = role,
                Technology = recipe.Technology,
                MachineGroups = RecipeMachineGroupIds(recipe)
                    .Where(machineGroups.ContainsKey)
                    .Select(id => new DedicationMachineGroupRefDto { Id = id, Name = machineGroups[id].Name, GroupType = machineGroups[id].GroupType.ToString() })
                    .ToList()
            });
        }

        var rules = await _context.TechnicianRules
            .AsNoTracking()
            .Where(r => r.ScopeType == "machine" && r.AssignedByRole == "group" && r.TechnicianId == idText)
            .ToListAsync(cancellationToken);
        var ruleMachineIds = rules.Select(r => Guid.TryParse(r.TargetId, out var id) ? id : Guid.Empty).ToList();
        var machines = await _context.Machines
            .AsNoTracking()
            .Where(m => ruleMachineIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, cancellationToken);
        foreach (var rule in rules)
        {
            if (!Guid.TryParse(rule.TargetId, out var machineId) || !machines.TryGetValue(machineId, out var machine)) continue;
            dto.MachineDedications.Add(new PersonnelGroupMachineDedicationDto
            {
                RuleId = rule.Id,
                MachineId = machine.Id,
                MachineName = machine.Name,
                CustomIdentifier = machine.CustomIdentifier,
                Technology = string.IsNullOrWhiteSpace(rule.CategoryFilter) ? "General" : rule.CategoryFilter
            });
        }

        return dto;
    }

    public async Task<PersonnelGroupDto?> UpdatePersonnelGroupAsync(Guid groupId, PersonnelGroupUpdateRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Name)) throw new ArgumentException("A personnel group needs a name.", nameof(request));

        var group = await _context.PersonnelGroups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group == null) return null;
        TenantWriteScope.EnsureMayChange(_context, group.OrganizationId);

        group.Name = request.Name.Trim();
        group.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        group.Discipline = request.Discipline;
        group.ShiftPattern = string.IsNullOrWhiteSpace(request.ShiftPattern) ? null : request.ShiftPattern.Trim();
        await _context.SaveChangesAsync(cancellationToken);

        var users = await UserDirectoryAsync(group.Members.Select(m => m.UserId), cancellationToken);
        return MapGroup(group, users, new PersonnelGroupDto());
    }

    public async Task<PersonnelGroupMembershipResult> AddPersonnelGroupMemberAsync(Guid groupId, PersonnelGroupMemberRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.UserId)) throw new ArgumentException("A user id is required.", nameof(request));
        var userId = request.UserId.Trim();

        var group = await _context.PersonnelGroups.Include(g => g.Members).FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group == null) return PersonnelGroupMembershipResult.GroupNotFound;
        TenantWriteScope.EnsureMayChange(_context, group.OrganizationId);

        var user = await _context.AuthUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user == null) return PersonnelGroupMembershipResult.UserNotFound;

        // An organisation's team holds only that organisation's people; a global team anyone's.
        if (group.OrganizationId != null &&
            !await _context.AuthMembers.AnyAsync(m => m.UserId == userId && m.OrganizationId == group.OrganizationId, cancellationToken))
        {
            return PersonnelGroupMembershipResult.UserOutsideOrganization;
        }

        if (group.Members.Any(m => m.UserId == userId)) return PersonnelGroupMembershipResult.Unchanged;

        _context.PersonnelGroupMembers.Add(new PersonnelGroupMember
        {
            Id = Guid.NewGuid(),
            PersonnelGroupId = group.Id,
            UserId = userId,
            UserName = string.IsNullOrWhiteSpace(user.Name) ? request.UserName : user.Name,
            JoinedAt = DateTimeOffset.UtcNow
        });
        await _context.SaveChangesAsync(cancellationToken);
        return PersonnelGroupMembershipResult.Changed;
    }

    public async Task<PersonnelGroupMembershipResult> RemovePersonnelGroupMemberAsync(Guid groupId, string userId, CancellationToken cancellationToken = default)
    {
        var group = await _context.PersonnelGroups.FirstOrDefaultAsync(g => g.Id == groupId, cancellationToken);
        if (group == null) return PersonnelGroupMembershipResult.GroupNotFound;
        TenantWriteScope.EnsureMayChange(_context, group.OrganizationId);

        var rows = await _context.PersonnelGroupMembers
            .Where(m => m.PersonnelGroupId == groupId && m.UserId == userId)
            .ToListAsync(cancellationToken);
        if (rows.Count == 0) return PersonnelGroupMembershipResult.Unchanged;

        _context.PersonnelGroupMembers.RemoveRange(rows);
        await _context.SaveChangesAsync(cancellationToken);
        return PersonnelGroupMembershipResult.Changed;
    }

    public async Task<DedicationMatrixDto> GetDedicationMatrixAsync(CancellationToken cancellationToken = default)
    {
        // Machine groups carry no read filter; show the caller's organisation's and platform-managed ones.
        var scope = _context.CurrentOrganizationId;
        var machineGroups = await _context.MachineGroups
            .AsNoTracking()
            .Include(g => g.Memberships)
            .Where(g => scope == null || g.OrganizationId == null || g.OrganizationId == scope)
            .OrderBy(g => g.Name)
            .ToListAsync(cancellationToken);
        var personnelGroups = await _context.PersonnelGroups
            .AsNoTracking()
            .Include(g => g.Members)
            .OrderBy(g => g.Name)
            .ToListAsync(cancellationToken);
        var recipes = await _context.DelegationRecipes
            .AsNoTracking()
            .Include(r => r.MaintenanceGroups)
            .Include(r => r.MachineGroups)
            .ToListAsync(cancellationToken);

        var groupById = machineGroups.ToDictionary(g => g.Id);
        var personnelById = personnelGroups.ToDictionary(g => g.Id);

        // Technicians: every member of a visible team, every recipe's named technician and every group lead.
        var technicianNames = new Dictionary<string, string>();
        void NoteTechnician(string? id, string? name)
        {
            if (string.IsNullOrWhiteSpace(id)) return;
            if (!technicianNames.TryGetValue(id, out var known) || (known == id && !string.IsNullOrWhiteSpace(name)))
                technicianNames[id] = string.IsNullOrWhiteSpace(name) ? id : name;
        }
        foreach (var member in personnelGroups.SelectMany(g => g.Members)) NoteTechnician(member.UserId, member.UserName);
        foreach (var recipe in recipes) NoteTechnician(recipe.PrimaryUserId, recipe.PrimaryUserName);
        foreach (var group in machineGroups) NoteTechnician(group.LeadEngineerId, group.LeadEngineerName);
        var directory = await UserDirectoryAsync(technicianNames.Keys, cancellationToken);
        foreach (var id in technicianNames.Keys.ToList())
        {
            if (directory.TryGetValue(id, out var user) && !string.IsNullOrWhiteSpace(user.Name)) technicianNames[id] = user.Name;
        }

        // Direct dedications per machine group.
        var direct = new Dictionary<Guid, List<DedicationMatrixCellDto>>();
        void AddDirect(MachineGroup group, DedicationMatrixCellDto cell)
        {
            if (!direct.TryGetValue(group.Id, out var list)) direct[group.Id] = list = new();
            // One cell per target and machine group; an active recipe wins over an inactive one.
            var existing = list.FindIndex(c => c.TargetType == cell.TargetType && c.TargetId == cell.TargetId);
            if (existing >= 0)
            {
                if (!list[existing].RecipeIsActive && cell.RecipeIsActive) list[existing] = cell;
                return;
            }
            list.Add(cell);
        }

        foreach (var group in machineGroups.Where(g => !string.IsNullOrWhiteSpace(g.LeadEngineerId)))
        {
            AddDirect(group, new DedicationMatrixCellDto
            {
                MachineGroupId = group.Id,
                TargetType = "person",
                TargetId = group.LeadEngineerId!,
                TargetName = technicianNames.GetValueOrDefault(group.LeadEngineerId!, group.LeadEngineerName ?? group.LeadEngineerId!),
                IsDirect = true,
                SourceMachineGroupId = group.Id,
                SourceMachineGroupName = group.Name,
                Source = "group_lead"
            });
        }

        foreach (var recipe in recipes)
        {
            foreach (var machineGroupId in RecipeMachineGroupIds(recipe))
            {
                if (!groupById.TryGetValue(machineGroupId, out var group)) continue;
                foreach (var personnelGroupId in RecipePersonnelGroupIds(recipe))
                {
                    if (!personnelById.TryGetValue(personnelGroupId, out var team)) continue;
                    AddDirect(group, RecipeCell(group, recipe, "group", team.Id.ToString(), team.Name));
                }
                if (!string.IsNullOrWhiteSpace(recipe.PrimaryUserId))
                {
                    AddDirect(group, RecipeCell(group, recipe, "person", recipe.PrimaryUserId, technicianNames.GetValueOrDefault(recipe.PrimaryUserId, recipe.PrimaryUserId)));
                }
            }
        }

        // Inheritance: a machine group inherits each target's dedication from its nearest dedicated ancestor.
        var cells = new List<DedicationMatrixCellDto>();
        foreach (var group in machineGroups)
        {
            var seen = new HashSet<string>();
            var visited = new HashSet<Guid>();
            MachineGroup? current = group;
            while (current != null && visited.Add(current.Id))
            {
                if (direct.TryGetValue(current.Id, out var list))
                {
                    foreach (var cell in list)
                    {
                        if (!seen.Add(cell.TargetType + ":" + cell.TargetId)) continue;
                        cells.Add(current.Id == group.Id ? cell : new DedicationMatrixCellDto
                        {
                            MachineGroupId = group.Id,
                            TargetType = cell.TargetType,
                            TargetId = cell.TargetId,
                            TargetName = cell.TargetName,
                            IsDirect = false,
                            SourceMachineGroupId = cell.SourceMachineGroupId,
                            SourceMachineGroupName = cell.SourceMachineGroupName,
                            Source = cell.Source,
                            RecipeId = cell.RecipeId,
                            RecipeName = cell.RecipeName,
                            RecipeIsActive = cell.RecipeIsActive
                        });
                    }
                }
                current = current.ParentId is { } parentId && groupById.TryGetValue(parentId, out var parent) ? parent : null;
            }
        }

        return new DedicationMatrixDto
        {
            MachineGroups = machineGroups.Select(g => new DedicationMatrixMachineGroupDto
            {
                Id = g.Id,
                Name = g.Name,
                ParentId = g.ParentId,
                GroupType = g.GroupType.ToString(),
                OrganizationId = g.OrganizationId,
                LeadEngineerId = g.LeadEngineerId,
                LeadEngineerName = g.LeadEngineerName,
                DirectMachineCount = g.GetMachineIds().Count
            }).ToList(),
            PersonnelGroups = personnelGroups.Select(g => new DedicationMatrixPersonnelGroupDto
            {
                Id = g.Id,
                Name = g.Name,
                Discipline = g.Discipline,
                ShiftPattern = g.ShiftPattern,
                OrganizationId = g.OrganizationId,
                MemberUserIds = g.Members.Select(m => m.UserId).Distinct().ToList()
            }).ToList(),
            Technicians = technicianNames
                .Select(kv => new DedicationMatrixTechnicianDto
                {
                    UserId = kv.Key,
                    UserName = kv.Value,
                    PersonnelGroupIds = personnelGroups.Where(g => g.Members.Any(m => m.UserId == kv.Key)).Select(g => g.Id).ToList()
                })
                .OrderBy(t => t.UserName, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Cells = cells
        };
    }

    public async Task<DedicationMatrixCellDto> DedicateToMachineGroupAsync(MachineGroupDedicationRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.TargetId)) throw new ArgumentException("A dedication target id is required.", nameof(request));
        var targetType = NormalizeTargetType(request.TargetType);
        var targetId = request.TargetId.Trim();

        var scope = _context.CurrentOrganizationId;
        var machineGroup = await _context.MachineGroups.AsNoTracking()
            .FirstOrDefaultAsync(g => g.Id == request.MachineGroupId && (scope == null || g.OrganizationId == null || g.OrganizationId == scope), cancellationToken)
            ?? throw new KeyNotFoundException($"Machine group '{request.MachineGroupId}' was not found.");

        var recipes = await _context.DelegationRecipes
            .Include(r => r.MaintenanceGroups)
            .Include(r => r.MachineGroups)
            .ToListAsync(cancellationToken);
        var existing = recipes.FirstOrDefault(r => r.IsActive &&
            RecipeMachineGroupIds(r).Contains(machineGroup.Id) && RecipeNamesTarget(r, targetType, targetId));
        if (existing != null) return RecipeCell(machineGroup, existing, targetType, targetId, request.TargetName ?? targetId);

        var dto = new DelegationRecipeDto
        {
            Description = DedicationBoardRecipeDescription,
            MachineGroupIds = new List<Guid> { machineGroup.Id },
            IsActive = true
        };
        string targetName;
        if (targetType == "group")
        {
            if (!Guid.TryParse(targetId, out var personnelGroupId)) throw new ArgumentException("The personnel group id is not valid.", nameof(request));
            var team = await _context.PersonnelGroups.AsNoTracking().FirstOrDefaultAsync(g => g.Id == personnelGroupId, cancellationToken)
                ?? throw new KeyNotFoundException($"Personnel group '{targetId}' was not found.");
            targetName = team.Name;
            dto.Discipline = team.Discipline;
            dto.PrimaryPersonnelGroupId = team.Id;
            dto.MaintenanceGroupIds = new List<Guid> { team.Id };
        }
        else
        {
            var user = await _context.AuthUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == targetId, cancellationToken)
                ?? throw new KeyNotFoundException($"User '{targetId}' was not found.");
            if (scope != null && !await _context.AuthMembers.AnyAsync(m => m.UserId == targetId && m.OrganizationId == scope, cancellationToken))
            {
                throw new ArgumentException("The technician is not a member of your organisation.", nameof(request));
            }
            targetName = string.IsNullOrWhiteSpace(user.Name) ? targetId : user.Name;
            dto.Discipline = DelegationDiscipline.General;
            dto.PrimaryUserId = targetId;
            dto.PrimaryUserName = targetName;
        }
        dto.Name = $"{targetName} → {machineGroup.Name}";

        var saved = await CreateOrUpdateRecipeAsync(dto, cancellationToken);
        return new DedicationMatrixCellDto
        {
            MachineGroupId = machineGroup.Id,
            TargetType = targetType,
            TargetId = targetId,
            TargetName = targetName,
            IsDirect = true,
            SourceMachineGroupId = machineGroup.Id,
            SourceMachineGroupName = machineGroup.Name,
            Source = "recipe",
            RecipeId = saved.Id,
            RecipeName = saved.Name,
            RecipeIsActive = true
        };
    }

    /// <summary>
    /// Removes a direct dedication of the target from the machine group: a recipe made only for this pair is
    /// deleted; a recipe covering more machine groups or naming more teams just loses this machine group or target.
    /// Returns the number of recipes changed (0: nothing to remove). Group leads are changed on the machine group.
    /// </summary>
    public async Task<int> RemoveMachineGroupDedicationAsync(Guid machineGroupId, string targetType, string targetId, CancellationToken cancellationToken = default)
    {
        targetType = NormalizeTargetType(targetType);
        var recipes = await _context.DelegationRecipes
            .Include(r => r.MaintenanceGroups)
            .Include(r => r.MachineGroups)
            .ToListAsync(cancellationToken);
        var matching = recipes.Where(r => RecipeMachineGroupIds(r).Contains(machineGroupId) && RecipeNamesTarget(r, targetType, targetId)).ToList();
        foreach (var recipe in matching) TenantWriteScope.EnsureMayChange(_context, recipe.OrganizationId);

        var deleted = new List<Guid>();
        foreach (var recipe in matching)
        {
            var machineGroupIds = RecipeMachineGroupIds(recipe);
            var personnelGroupIds = RecipePersonnelGroupIds(recipe);
            var otherTargets = targetType == "group"
                ? personnelGroupIds.Count(id => !id.ToString().Equals(targetId, StringComparison.OrdinalIgnoreCase)) + (string.IsNullOrWhiteSpace(recipe.PrimaryUserId) ? 0 : 1)
                : personnelGroupIds.Count;

            if (machineGroupIds.Count > 1)
            {
                // The recipe stays for its other machine groups.
                recipe.MachineGroupIds = machineGroupIds.Where(id => id != machineGroupId).ToList();
                _context.DelegationMachineGroups.RemoveRange(recipe.MachineGroups.Where(j => j.MachineGroupId == machineGroupId).ToList());
            }
            else if (otherTargets > 0)
            {
                // The recipe stays for its other teams / technician on this machine group.
                if (targetType == "group")
                {
                    var teamId = Guid.Parse(targetId);
                    var remaining = personnelGroupIds.Where(id => id != teamId).ToList();
                    recipe.MaintenanceGroupIds = remaining;
                    _context.DelegationMaintenanceGroups.RemoveRange(recipe.MaintenanceGroups.Where(j => j.MaintenanceGroupId == teamId).ToList());
                    if (recipe.PrimaryPersonnelGroupId == teamId) recipe.PrimaryPersonnelGroupId = remaining.Count > 0 ? remaining[0] : null;
                }
                else
                {
                    recipe.PrimaryUserId = null;
                    recipe.PrimaryUserName = null;
                }
            }
            else
            {
                deleted.Add(recipe.Id);
                continue;
            }
            recipe.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await _context.SaveChangesAsync(cancellationToken);
        foreach (var id in deleted) await DeleteRecipeAsync(id, cancellationToken);
        return matching.Count;
    }

    /// <summary>Marks the recipes the dedications board creates (one machine group, one team or technician).</summary>
    internal const string DedicationBoardRecipeDescription = "Dedication created on the dedications board.";

    /// <summary>
    /// Recipes the dedications board created only for this team (no other team, technician or escalation group).
    /// They exist only to express the team's dedications, so deleting the team deletes them too; hand-made recipes
    /// that name the team still block the delete.
    /// </summary>
    private async Task<List<Guid>> BoardRecipesOnlyForTeamAsync(Guid teamId, CancellationToken cancellationToken)
    {
        var recipes = await _context.DelegationRecipes
            .Include(r => r.MaintenanceGroups)
            .Where(r => r.Description == DedicationBoardRecipeDescription)
            .ToListAsync(cancellationToken);
        return recipes
            .Where(r => string.IsNullOrWhiteSpace(r.PrimaryUserId) && r.EscalationGroupId == null)
            .Where(r => RecipePersonnelGroupIds(r) is { Count: 1 } ids && ids[0] == teamId)
            .Where(r => r.PrimaryPersonnelGroupId == null || r.PrimaryPersonnelGroupId == teamId)
            .Select(r => r.Id)
            .ToList();
    }

    private static string NormalizeTargetType(string? targetType) =>
        string.Equals(targetType, "person", StringComparison.OrdinalIgnoreCase) || string.Equals(targetType, "user", StringComparison.OrdinalIgnoreCase)
            ? "person"
            : "group";

    private static List<Guid> RecipeMachineGroupIds(DelegationRecipe recipe)
    {
        var ids = recipe.MachineGroupIds;
        foreach (var junction in recipe.MachineGroups) if (!ids.Contains(junction.MachineGroupId)) ids.Add(junction.MachineGroupId);
        return ids;
    }

    private static List<Guid> RecipePersonnelGroupIds(DelegationRecipe recipe)
    {
        var ids = recipe.MaintenanceGroupIds; // includes the primary group
        foreach (var junction in recipe.MaintenanceGroups) if (!ids.Contains(junction.MaintenanceGroupId)) ids.Add(junction.MaintenanceGroupId);
        return ids;
    }

    private static bool RecipeNamesTarget(DelegationRecipe recipe, string targetType, string targetId) =>
        targetType == "group"
            ? RecipePersonnelGroupIds(recipe).Any(id => id.ToString().Equals(targetId, StringComparison.OrdinalIgnoreCase))
            : recipe.PrimaryUserId == targetId;

    private static DedicationMatrixCellDto RecipeCell(MachineGroup group, DelegationRecipe recipe, string targetType, string targetId, string targetName) => new()
    {
        MachineGroupId = group.Id,
        TargetType = targetType,
        TargetId = targetId,
        TargetName = targetName,
        IsDirect = true,
        SourceMachineGroupId = group.Id,
        SourceMachineGroupName = group.Name,
        Source = "recipe",
        RecipeId = recipe.Id,
        RecipeName = recipe.Name,
        RecipeIsActive = recipe.IsActive
    };

    private async Task<Dictionary<string, AuthUser>> UserDirectoryAsync(IEnumerable<string> userIds, CancellationToken cancellationToken)
    {
        var ids = userIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct().ToList();
        if (ids.Count == 0) return new();
        return await _context.AuthUsers.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, cancellationToken);
    }

    private static T MapGroup<T>(PersonnelGroup group, IReadOnlyDictionary<string, AuthUser> users, T dto) where T : PersonnelGroupDto
    {
        dto.Id = group.Id;
        dto.Name = group.Name;
        dto.Description = group.Description;
        dto.Discipline = group.Discipline;
        dto.ShiftPattern = group.ShiftPattern;
        dto.OrganizationId = group.OrganizationId;
        var members = group.Members.GroupBy(m => m.UserId).Select(g => g.First()).ToList();
        dto.MemberUserIds = members.Select(m => m.UserId).ToList();
        dto.Members = members
            .Select(m =>
            {
                users.TryGetValue(m.UserId, out var user);
                return new PersonnelGroupMemberDto
                {
                    UserId = m.UserId,
                    UserName = !string.IsNullOrWhiteSpace(user?.Name) ? user!.Name : m.UserName ?? m.UserId,
                    Email = user?.Email,
                    Role = user?.Role,
                    JoinedAt = m.JoinedAt
                };
            })
            .OrderBy(m => m.UserName, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return dto;
    }
}

public enum PersonnelGroupMembershipResult
{
    Changed,
    Unchanged,
    GroupNotFound,
    UserNotFound,
    UserOutsideOrganization
}
