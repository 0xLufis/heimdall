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

// Personnel resolution: recipe, group, skill and on-call fallback for a machine.
public partial class DelegationRecipeService
{
    public async Task<ResolvedPersonnelDto> ResolvePersonnelForMachineAsync(
        Guid machineId,
        DelegationDiscipline discipline = DelegationDiscipline.General,
        WorkerScheduleType scheduleType = WorkerScheduleType.Shift,
        string? technology = null,
        CancellationToken cancellationToken = default)
    {
        // 1. Fetch Machine with its complete hierarchy and context
        var machine = await _context.Machines
            .Include(m => m.Controllers)
            .Include(m => m.SubMachines)
            .Include(m => m.ParentMachine)
            .Include(m => m.SubLineGroup)
            .Include(m => m.LineGroup)
            .Include(m => m.ProjectGroup)
            .Include(m => m.BusinessUnitGroup)
            .Include(m => m.DelegationBindings)
                .ThenInclude(b => b.DelegationRecipe)
                    .ThenInclude(r => r!.PrimaryPersonnelGroup)
                        .ThenInclude(g => g!.Members)
            .Include(m => m.DelegationBindings)
                .ThenInclude(b => b.DelegationRecipe)
                    .ThenInclude(r => r!.MaintenanceGroups)
                        .ThenInclude(mg => mg.MaintenanceGroup)
                            .ThenInclude(g => g!.Members)
            .Include(m => m.DelegationBindings)
                .ThenInclude(b => b.DelegationRecipe)
                    .ThenInclude(r => r!.EscalationGroup)
            .FirstOrDefaultAsync(m => m.Id == machineId, cancellationToken);

        if (machine == null)
        {
            return new ResolvedPersonnelDto
            {
                DelegationRecipeId = Guid.Empty,
                RecipeName = "UnknownMachine",
                Discipline = discipline,
                ResolutionReason = $"Machine '{machineId}' was not found.",
                DedicationSource = "fallback"
            };
        }

        // Determine effective technology
        string? effectiveTech = technology;
        if (string.IsNullOrWhiteSpace(effectiveTech))
        {
            if (machine.Technologies != null && machine.Technologies.Count > 0)
                effectiveTech = machine.Technologies[0];
            else if (!string.IsNullOrWhiteSpace(machine.MachineType))
                effectiveTech = machine.MachineType;
            else if (discipline != DelegationDiscipline.General)
                effectiveTech = discipline.ToString();
        }

        // Only the machine's organisation's catalogue rows and global ones apply to it, whatever the caller's
        // scope (machine-raised tickets resolve without a tenant scope).
        var owner = machine.OrganizationId;

        // Load active technician rules
        var techRules = await _context.TechnicianRules
            .AsNoTracking()
            .Where(r => r.OrganizationId == null || r.OrganizationId == owner)
            .ToListAsync(cancellationToken);

        // Load all active delegation recipes (with maintenance & machine group junctions)
        var allRecipes = await _context.DelegationRecipes
            .Where(r => r.OrganizationId == null || r.OrganizationId == owner)
            .Include(r => r.PrimaryPersonnelGroup).ThenInclude(g => g!.Members)
            .Include(r => r.EscalationGroup)
            .Include(r => r.MaintenanceGroups).ThenInclude(mg => mg.MaintenanceGroup).ThenInclude(g => g!.Members)
            .Include(r => r.MachineGroups)
            .Where(r => r.IsActive)
            .ToListAsync(cancellationToken);

        // Group IDs applicable to this machine
        var machineGroupIds = new HashSet<Guid>();
        if (machine.SubLineGroupId.HasValue) machineGroupIds.Add(machine.SubLineGroupId.Value);
        if (machine.LineGroupId.HasValue) machineGroupIds.Add(machine.LineGroupId.Value);
        if (machine.ProjectGroupId.HasValue) machineGroupIds.Add(machine.ProjectGroupId.Value);
        if (machine.BusinessUnitGroupId.HasValue) machineGroupIds.Add(machine.BusinessUnitGroupId.Value);

        // Include any explicit manual machine group memberships
        var manualMemberships = await _context.MachineGroupMemberships
            .Where(m => m.MachineId == machine.Id)
            .Select(m => m.GroupId)
            .ToListAsync(cancellationToken);
        foreach (var mgId in manualMemberships) machineGroupIds.Add(mgId);

        // ─────────────────────────────────────────────────────────────────────
        // PRIORITY 1: Technology Dedication Primarily & Technological Group Autosuperseding
        // "Technological groups are automatically dedicated to machines if the machine possesses
        // their tech but this can be superseded when a member of the group is dedicated"
        // ─────────────────────────────────────────────────────────────────────
        if (!string.IsNullOrWhiteSpace(effectiveTech))
        {
            // Find any technological personnel groups matching effectiveTech
            var techPersonnelGroups = await _context.PersonnelGroups
                .Include(g => g.Members)
                .Where(g => g.OrganizationId == null || g.OrganizationId == owner)
                .Where(g => g.Discipline.ToString().ToLower() == effectiveTech.ToLower() ||
                            g.Name.ToLower().Contains(effectiveTech.ToLower()) ||
                            effectiveTech.ToLower().Contains(g.Discipline.ToString().ToLower()))
                .ToListAsync(cancellationToken);

            // Check if a dedicated technician on the machine for this technology (or general) exists:
            var directMachineTechRule = techRules.FirstOrDefault(r =>
                string.Equals(r.ScopeType, "machine", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.TargetId, machine.Id.ToString(), StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.CategoryFilter, effectiveTech, StringComparison.OrdinalIgnoreCase))
                ?? techRules.FirstOrDefault(r =>
                string.Equals(r.ScopeType, "machine", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.TargetId, machine.Id.ToString(), StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(r.CategoryFilter) || string.Equals(r.CategoryFilter, "General", StringComparison.OrdinalIgnoreCase)));

            string? machineDedicatedUserId = directMachineTechRule?.TechnicianId ?? machine.PreferredTechnicianId;
            string? machineDedicatedUserName = directMachineTechRule?.TechnicianName ?? machine.PreferredTechnicianName;

            if (!string.IsNullOrWhiteSpace(machineDedicatedUserId))
            {
                var overriddenGroup = techPersonnelGroups.FirstOrDefault(g =>
                    g.Members.Any(m => m.UserId == machineDedicatedUserId));

                if (overriddenGroup != null)
                {
                    return new ResolvedPersonnelDto
                    {
                        DelegationRecipeId = Guid.Empty,
                        RecipeName = $"TechMemberDedication_{effectiveTech}",
                        Discipline = discipline,
                        Technology = effectiveTech,
                        EffectiveAssigneeId = machineDedicatedUserId,
                        EffectiveAssigneeName = machineDedicatedUserName ?? machineDedicatedUserId,
                        EffectiveGroupId = overriddenGroup.Id,
                        EffectiveGroupName = overriddenGroup.Name,
                        IsOnCallFallback = false,
                        IsEscalated = false,
                        DedicationSource = "technology_member_override",
                        ResolutionReason = $"Dedicated specialist '{machineDedicatedUserName ?? machineDedicatedUserId}' supersedes technological group '{overriddenGroup.Name}' for '{effectiveTech}' on this machine."
                    };
                }

                // If explicitly dedicated to this machine for this specific technology, resolve directly
                if (directMachineTechRule != null && string.Equals(directMachineTechRule.CategoryFilter, effectiveTech, StringComparison.OrdinalIgnoreCase))
                {
                    return new ResolvedPersonnelDto
                    {
                        DelegationRecipeId = Guid.Empty,
                        RecipeName = $"TechDedication_{effectiveTech}_{directMachineTechRule.TechnicianName}",
                        Discipline = discipline,
                        Technology = effectiveTech,
                        EffectiveAssigneeId = directMachineTechRule.TechnicianId,
                        EffectiveAssigneeName = directMachineTechRule.TechnicianName,
                        EffectiveGroupId = null,
                        EffectiveGroupName = null,
                        IsOnCallFallback = false,
                        IsEscalated = false,
                        DedicationSource = "technology_machine_dedication",
                        ResolutionReason = $"Dedicated directly to this machine for technology '{effectiveTech}'."
                    };
                }
            }

            // 1a. Check technology-specific technician routing rule
            var techRule = techRules.FirstOrDefault(r =>
                string.Equals(r.ScopeType, "technology", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.TargetId, effectiveTech, StringComparison.OrdinalIgnoreCase));

            if (techRule != null)
            {
                return new ResolvedPersonnelDto
                {
                    DelegationRecipeId = Guid.Empty,
                    RecipeName = $"TechDedication_{effectiveTech}",
                    Discipline = discipline,
                    Technology = effectiveTech,
                    EffectiveAssigneeId = techRule.TechnicianId,
                    EffectiveAssigneeName = techRule.TechnicianName,
                    EffectiveGroupId = null,
                    EffectiveGroupName = null,
                    IsOnCallFallback = false,
                    IsEscalated = false,
                    DedicationSource = "technology_dedication",
                    ResolutionReason = $"Resolved primarily by dedicated technology technician rule for '{effectiveTech}'."
                };
            }

            // 1b. Check recipes with technology dedication matching effectiveTech or discipline
            var matchingTechRecipes = allRecipes
                .Where(r => (string.Equals(r.Technology, effectiveTech, StringComparison.OrdinalIgnoreCase) ||
                            (r.Discipline == discipline && discipline != DelegationDiscipline.General)) &&
                            r.IsTechnologyPrimary)
                .ToList();

            // Order by specificity: directly bound to machine > targeting machine's groups > global technology
            var directBindingRecipe = machine.DelegationBindings
                .Where(b => b.IsActive && b.DelegationRecipe != null &&
                           (string.Equals(b.DelegationRecipe.Technology, effectiveTech, StringComparison.OrdinalIgnoreCase) ||
                            b.DelegationRecipe.Discipline == discipline ||
                            b.Discipline == discipline))
                .Select(b => b.DelegationRecipe!)
                .FirstOrDefault();

            var techRecipe = directBindingRecipe
                ?? matchingTechRecipes.FirstOrDefault(r => r.MachineGroups.Any(mg => machineGroupIds.Contains(mg.MachineGroupId)) ||
                                                          r.MachineGroupIds.Any(id => machineGroupIds.Contains(id)))
                ?? matchingTechRecipes.FirstOrDefault(r => r.MachineGroups.Count == 0 && r.MachineGroupIds.Count == 0);

            if (techRecipe != null)
            {
                var resolvedTech = await EvaluateRecipePersonnelAsync(techRecipe, scheduleType, cancellationToken);
                resolvedTech.Technology = effectiveTech;
                resolvedTech.DedicationSource = "technology_dedication";
                resolvedTech.ResolutionReason = !string.IsNullOrWhiteSpace(resolvedTech.ResolutionReason)
                    ? $"Resolved primarily by technology dedication recipe '{techRecipe.Name}' for '{effectiveTech}': {resolvedTech.ResolutionReason}"
                    : $"Resolved primarily by technology dedication recipe '{techRecipe.Name}' for '{effectiveTech}'.";
                return resolvedTech;
            }

            // 1c. Automatic dedication of technological group matching machine's technology
            if (techPersonnelGroups.Count > 0)
            {
                var autoTechGroup = techPersonnelGroups.First();
                var firstMember = autoTechGroup.Members.FirstOrDefault();
                return new ResolvedPersonnelDto
                {
                    DelegationRecipeId = Guid.Empty,
                    RecipeName = $"TechnologicalGroup_{autoTechGroup.Name}",
                    Discipline = discipline,
                    Technology = effectiveTech,
                    EffectiveAssigneeId = firstMember?.UserId,
                    EffectiveAssigneeName = firstMember?.UserName ?? autoTechGroup.Name,
                    EffectiveGroupId = autoTechGroup.Id,
                    EffectiveGroupName = autoTechGroup.Name,
                    IsOnCallFallback = false,
                    IsEscalated = false,
                    DedicationSource = "technological_group_auto",
                    ResolutionReason = $"Automatically dedicated via technological group '{autoTechGroup.Name}' matching machine technology '{effectiveTech}'."
                };
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // PRIORITY 2: Complete Machine Dedication
        // "still allow for complete machine dedications"
        // ─────────────────────────────────────────────────────────────────────
        // 2a. Direct machine preferred technician
        if (!string.IsNullOrWhiteSpace(machine.PreferredTechnicianId))
        {
            return new ResolvedPersonnelDto
            {
                DelegationRecipeId = Guid.Empty,
                RecipeName = "DefaultMachineTechnician",
                Discipline = discipline,
                Technology = effectiveTech,
                EffectiveAssigneeId = machine.PreferredTechnicianId,
                EffectiveAssigneeName = machine.PreferredTechnicianName ?? machine.PreferredTechnicianId,
                EffectiveGroupId = null,
                EffectiveGroupName = null,
                IsOnCallFallback = false,
                IsEscalated = false,
                DedicationSource = "complete_machine_dedication",
                ResolutionReason = "Resolved to complete machine dedicated preferred technician."
            };
        }

        // 2b. Machine-scoped technician rule
        var machineRule = techRules.FirstOrDefault(r =>
            string.Equals(r.ScopeType, "machine", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.TargetId, machine.Id.ToString(), StringComparison.OrdinalIgnoreCase));

        if (machineRule != null)
        {
            return new ResolvedPersonnelDto
            {
                DelegationRecipeId = Guid.Empty,
                RecipeName = $"MachineDedication_{machine.Name}",
                Discipline = discipline,
                Technology = effectiveTech,
                EffectiveAssigneeId = machineRule.TechnicianId,
                EffectiveAssigneeName = machineRule.TechnicianName,
                EffectiveGroupId = null,
                EffectiveGroupName = null,
                IsOnCallFallback = false,
                IsEscalated = false,
                DedicationSource = "complete_machine_dedication",
                ResolutionReason = "Resolved to complete machine dedication rule."
            };
        }

        // 2c. Direct machine delegation binding (general or marked as complete dedication)
        var completeMachineRecipe = machine.DelegationBindings
            .Where(b => b.IsActive && b.DelegationRecipe != null &&
                       (b.DelegationRecipe.IsCompleteMachineDedication || b.Discipline == DelegationDiscipline.General || b.DelegationRecipe.Discipline == DelegationDiscipline.General))
            .Select(b => b.DelegationRecipe!)
            .FirstOrDefault();

        if (completeMachineRecipe != null)
        {
            var resolvedComplete = await EvaluateRecipePersonnelAsync(completeMachineRecipe, scheduleType, cancellationToken);
            resolvedComplete.Technology = effectiveTech;
            resolvedComplete.DedicationSource = "complete_machine_dedication";
            resolvedComplete.ResolutionReason = !string.IsNullOrWhiteSpace(resolvedComplete.ResolutionReason)
                ? $"Resolved to complete machine delegation recipe '{completeMachineRecipe.Name}': {resolvedComplete.ResolutionReason}"
                : $"Resolved to complete machine delegation recipe '{completeMachineRecipe.Name}'.";
            return resolvedComplete;
        }

        // 2d. Sub-machine inheritance: if this is a sub-machine, check parent cell / roundtable complete dedication
        if (machine.ParentMachineId.HasValue && machine.ParentMachine != null)
        {
            if (!string.IsNullOrWhiteSpace(machine.ParentMachine.PreferredTechnicianId))
            {
                return new ResolvedPersonnelDto
                {
                    DelegationRecipeId = Guid.Empty,
                    RecipeName = $"ParentCellTechnician_{machine.ParentMachine.Name}",
                    Discipline = discipline,
                    Technology = effectiveTech,
                    EffectiveAssigneeId = machine.ParentMachine.PreferredTechnicianId,
                    EffectiveAssigneeName = machine.ParentMachine.PreferredTechnicianName ?? machine.ParentMachine.PreferredTechnicianId,
                    EffectiveGroupId = null,
                    EffectiveGroupName = null,
                    IsOnCallFallback = false,
                    IsEscalated = false,
                    DedicationSource = "complete_machine_dedication",
                    ResolutionReason = $"Resolved to parent cell/roundtable complete machine dedication ({machine.ParentMachine.Name})."
                };
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // PRIORITY 3: Machine Group Hierarchy Dedication
        // Hierarchy: Sub-Line > Line > Project > Business Unit
        // ─────────────────────────────────────────────────────────────────────
        var hierarchyGroups = new List<MachineGroup?>();
        if (machine.SubLineGroup != null) hierarchyGroups.Add(machine.SubLineGroup);
        if (machine.LineGroup != null) hierarchyGroups.Add(machine.LineGroup);
        if (machine.ProjectGroup != null) hierarchyGroups.Add(machine.ProjectGroup);
        if (machine.BusinessUnitGroup != null) hierarchyGroups.Add(machine.BusinessUnitGroup);

        foreach (var group in hierarchyGroups.Where(g => g != null))
        {
            // Lead engineer on the group
            if (!string.IsNullOrWhiteSpace(group!.LeadEngineerId))
            {
                return new ResolvedPersonnelDto
                {
                    DelegationRecipeId = Guid.Empty,
                    RecipeName = $"LeadEngineer_{group.Name}",
                    Discipline = discipline,
                    Technology = effectiveTech,
                    EffectiveAssigneeId = group.LeadEngineerId,
                    EffectiveAssigneeName = group.LeadEngineerName ?? group.LeadEngineerId,
                    EffectiveGroupId = group.Id,
                    EffectiveGroupName = group.Name,
                    IsOnCallFallback = false,
                    IsEscalated = false,
                    DedicationSource = "machine_group",
                    ResolutionReason = $"Resolved to {group.GroupType} lead engineer for '{group.Name}'."
                };
            }

            // Recipe bound to this machine group
            var groupRecipe = allRecipes.FirstOrDefault(r =>
                r.MachineGroups.Any(mg => mg.MachineGroupId == group.Id) ||
                r.MachineGroupIds.Contains(group.Id));

            if (groupRecipe != null)
            {
                var resolvedGroup = await EvaluateRecipePersonnelAsync(groupRecipe, scheduleType, cancellationToken);
                resolvedGroup.Technology = effectiveTech;
                resolvedGroup.DedicationSource = "machine_group";
                resolvedGroup.ResolutionReason = !string.IsNullOrWhiteSpace(resolvedGroup.ResolutionReason)
                    ? $"Resolved to {group.GroupType} group recipe '{groupRecipe.Name}' for '{group.Name}': {resolvedGroup.ResolutionReason}"
                    : $"Resolved to {group.GroupType} group recipe '{groupRecipe.Name}' for '{group.Name}'.";
                return resolvedGroup;
            }
        }

        // ─────────────────────────────────────────────────────────────────────
        // PRIORITY 4: Any bound recipe on machine matching general discipline
        // ─────────────────────────────────────────────────────────────────────
        var generalBinding = machine.DelegationBindings.FirstOrDefault(b => b.IsActive && b.DelegationRecipe != null);
        if (generalBinding?.DelegationRecipe != null)
        {
            var resolvedGeneral = await EvaluateRecipePersonnelAsync(generalBinding.DelegationRecipe, scheduleType, cancellationToken);
            resolvedGeneral.Technology = effectiveTech;
            resolvedGeneral.DedicationSource = "fallback";
            return resolvedGeneral;
        }

        // ─────────────────────────────────────────────────────────────────────
        // PRIORITY 5: Fallback with SPOC / Owner information
        // ─────────────────────────────────────────────────────────────────────
        string fallbackReason = machine.PreferredTechnicianId != null
            ? "Resolved to machine dedicated preferred technician."
            : $"No delegation rule matched; Machine SPOC: {machine.Spoc ?? "Unassigned"}, Owner: {machine.Owner ?? "Unassigned"}.";

        return new ResolvedPersonnelDto
        {
            DelegationRecipeId = Guid.Empty,
            RecipeName = "DefaultFallback",
            Discipline = discipline,
            Technology = effectiveTech,
            EffectiveAssigneeId = machine.PreferredTechnicianId,
            EffectiveAssigneeName = machine.PreferredTechnicianName,
            EffectiveGroupId = null,
            EffectiveGroupName = null,
            IsOnCallFallback = false,
            IsEscalated = false,
            DedicationSource = "fallback",
            ResolutionReason = fallbackReason
        };
    }

    private async Task<ResolvedPersonnelDto> EvaluateRecipePersonnelAsync(
        DelegationRecipe recipe,
        WorkerScheduleType scheduleType,
        CancellationToken cancellationToken)
    {
        // Check OnCall schedule fallback
        if (scheduleType == WorkerScheduleType.OnCall && !string.IsNullOrWhiteSpace(recipe.OnCallFallbackUserId))
        {
            return new ResolvedPersonnelDto
            {
                DelegationRecipeId = recipe.Id,
                RecipeName = recipe.Name,
                Discipline = recipe.Discipline,
                EffectiveAssigneeId = recipe.OnCallFallbackUserId,
                EffectiveAssigneeName = recipe.OnCallFallbackUserName ?? recipe.OnCallFallbackUserId,
                EffectiveGroupId = recipe.PrimaryPersonnelGroupId,
                EffectiveGroupName = recipe.PrimaryPersonnelGroup?.Name,
                IsOnCallFallback = true,
                IsEscalated = false,
                ResolutionReason = "Resolved to recipe On-Call specialist fallback for off-hours event."
            };
        }

        // Collect all candidate personnel groups (1 or more maintenance groups + primary)
        var allGroups = new List<PersonnelGroup>();
        if (recipe.PrimaryPersonnelGroup != null) allGroups.Add(recipe.PrimaryPersonnelGroup);
        if (recipe.MaintenanceGroups != null)
        {
            foreach (var mg in recipe.MaintenanceGroups)
            {
                if (mg.MaintenanceGroup != null && !allGroups.Any(g => g.Id == mg.MaintenanceGroup.Id))
                    allGroups.Add(mg.MaintenanceGroup);
            }
        }

        // Collect all candidate member user IDs
        var allMembers = allGroups.SelectMany(g => g.Members).DistinctBy(m => m.UserId).ToList();
        var allMemberUserIds = allMembers.Select(m => m.UserId).ToList();

        // Check required skills against member user qualifications
        var requiredSkills = DeserializeListOrEmpty<string>(recipe.RequiredSkillCodesJson);

        if (allMemberUserIds.Count > 0 && requiredSkills.Count > 0)
        {
            var activeSkills = await _context.PersonnelSkills
                .Include(ps => ps.Skill)
                .Where(ps => allMemberUserIds.Contains(ps.UserId) &&
                             (ps.ExpiresAt == null || ps.ExpiresAt > DateTimeOffset.UtcNow) &&
                             requiredSkills.Contains(ps.Skill!.Code))
                .ToListAsync(cancellationToken);

            var qualifiedMemberId = activeSkills
                .GroupBy(ps => ps.UserId)
                .Where(g => requiredSkills.All(req => g.Any(s => s.Skill?.Code == req)))
                .Select(g => g.Key)
                .FirstOrDefault();

            if (!string.IsNullOrEmpty(qualifiedMemberId))
            {
                var qualifiedMember = allMembers.FirstOrDefault(m => m.UserId == qualifiedMemberId);
                var parentGroup = allGroups.FirstOrDefault(g => g.Members.Any(m => m.UserId == qualifiedMemberId));

                return new ResolvedPersonnelDto
                {
                    DelegationRecipeId = recipe.Id,
                    RecipeName = recipe.Name,
                    Discipline = recipe.Discipline,
                    EffectiveAssigneeId = qualifiedMemberId,
                    EffectiveAssigneeName = qualifiedMember?.UserName ?? qualifiedMemberId,
                    EffectiveGroupId = parentGroup?.Id ?? recipe.PrimaryPersonnelGroupId,
                    EffectiveGroupName = parentGroup?.Name ?? recipe.PrimaryPersonnelGroup?.Name,
                    IsOnCallFallback = false,
                    IsEscalated = false,
                    ResolutionReason = $"Resolved to certified group member matching required skills ({string.Join(", ", requiredSkills)})."
                };
            }
        }

        // Primary designated direct user on recipe
        if (!string.IsNullOrWhiteSpace(recipe.PrimaryUserId))
        {
            return new ResolvedPersonnelDto
            {
                DelegationRecipeId = recipe.Id,
                RecipeName = recipe.Name,
                Discipline = recipe.Discipline,
                EffectiveAssigneeId = recipe.PrimaryUserId,
                EffectiveAssigneeName = recipe.PrimaryUserName ?? recipe.PrimaryUserId,
                EffectiveGroupId = recipe.PrimaryPersonnelGroupId,
                EffectiveGroupName = recipe.PrimaryPersonnelGroup?.Name,
                IsOnCallFallback = false,
                IsEscalated = false,
                ResolutionReason = "Resolved to primary designated technician within group."
            };
        }

        // Primary personnel group or first maintenance group
        if (allGroups.Count > 0)
        {
            var primaryGroup = allGroups[0];
            return new ResolvedPersonnelDto
            {
                DelegationRecipeId = recipe.Id,
                RecipeName = recipe.Name,
                Discipline = recipe.Discipline,
                EffectiveAssigneeId = null,
                EffectiveAssigneeName = null,
                EffectiveGroupId = primaryGroup.Id,
                EffectiveGroupName = primaryGroup.Name,
                IsOnCallFallback = false,
                IsEscalated = false,
                ResolutionReason = $"Resolved to primary personnel group '{primaryGroup.Name}'."
            };
        }

        // Direct user fallback on recipe
        return new ResolvedPersonnelDto
        {
            DelegationRecipeId = recipe.Id,
            RecipeName = recipe.Name,
            Discipline = recipe.Discipline,
            EffectiveAssigneeId = recipe.PrimaryUserId,
            EffectiveAssigneeName = recipe.PrimaryUserName,
            EffectiveGroupId = null,
            EffectiveGroupName = null,
            IsOnCallFallback = false,
            IsEscalated = false,
            ResolutionReason = "Resolved to recipe primary designated technician."
        };
    }
}
