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

// Dedications: technicians and groups pinned to machines, viewed per machine and per user.
public partial class DelegationRecipeService
{
    public Task<MachineDedicationsDto> GetMachineDedicationsAsync(Guid machineId, CancellationToken cancellationToken = default)
        => GetMachineDedicationsAsync(machineId.ToString(), cancellationToken);

    public async Task<MachineDedicationsDto> GetMachineDedicationsAsync(string machineIdentifier, CancellationToken cancellationToken = default)
    {
        var machine = await FindMachineByIdentifierAsync(machineIdentifier, cancellationToken);

        if (machine == null)
        {
            return new MachineDedicationsDto
            {
                MachineId = Guid.TryParse(machineIdentifier, out var g) ? g : Guid.Empty,
                MachineName = machineIdentifier,
                CustomIdentifier = machineIdentifier,
                Technologies = new(),
                DirectDedications = new(),
                InheritedDedications = new(),
                TechnologicalGroupDedications = new()
            };
        }

        var techRules = await _context.TechnicianRules
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var personnelGroups = await _context.PersonnelGroups
            .AsNoTracking()
            .Include(g => g.Members)
            .ToListAsync(cancellationToken);

        var techList = GetEffectiveTechnologies(machine);

        // Fetch all machine-level rules for this machine
        var machineRules = techRules
            .Where(r => string.Equals(r.ScopeType, "machine", StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.TargetId, machine.Id.ToString(), StringComparison.OrdinalIgnoreCase))
            .ToList();

        var directDedications = new List<MachineDirectDedicationDto>();

        foreach (var rule in machineRules)
        {
            string tech = string.IsNullOrWhiteSpace(rule.CategoryFilter) ? "General" : rule.CategoryFilter;
            string targetType = string.Equals(rule.AssignedByRole, "group", StringComparison.OrdinalIgnoreCase) ? "group" : "person";

            PersonnelGroup? matchedOverrideGroup = null;
            if (targetType == "person")
            {
                matchedOverrideGroup = personnelGroups.FirstOrDefault(g =>
                    (string.Equals(tech, "General", StringComparison.OrdinalIgnoreCase)
                        ? techList.Any(t => string.Equals(g.Discipline.ToString(), t, StringComparison.OrdinalIgnoreCase) ||
                                            g.Name.Contains(t, StringComparison.OrdinalIgnoreCase))
                        : string.Equals(g.Discipline.ToString(), tech, StringComparison.OrdinalIgnoreCase) ||
                          g.Name.Contains(tech, StringComparison.OrdinalIgnoreCase) ||
                          tech.Contains(g.Discipline.ToString(), StringComparison.OrdinalIgnoreCase) ||
                          tech.Contains(g.Name, StringComparison.OrdinalIgnoreCase)) &&
                    g.Members.Any(m => m.UserId == rule.TechnicianId));
            }

            directDedications.Add(new MachineDirectDedicationDto
            {
                Id = rule.Id,
                TargetType = targetType,
                TargetId = rule.TechnicianId,
                TargetName = rule.TechnicianName,
                TargetEmail = rule.TechnicianEmail,
                Technology = tech,
                IsTechnologySpecific = !string.Equals(tech, "General", StringComparison.OrdinalIgnoreCase),
                IsGroupMemberOverride = matchedOverrideGroup != null,
                OverriddenGroupName = matchedOverrideGroup?.Name,
                AssignedAt = rule.CreatedAt
            });
        }

        // Backward compatibility: If machine.PreferredTechnicianId is set but not yet in directDedications
        if (!string.IsNullOrWhiteSpace(machine.PreferredTechnicianId) &&
            !directDedications.Any(d => d.TargetId == machine.PreferredTechnicianId && d.TargetType == "person"))
        {
            var matchedOverrideGroup = personnelGroups.FirstOrDefault(g =>
                techList.Any(t => string.Equals(g.Discipline.ToString(), t, StringComparison.OrdinalIgnoreCase) ||
                                  g.Name.Contains(t, StringComparison.OrdinalIgnoreCase)) &&
                g.Members.Any(m => m.UserId == machine.PreferredTechnicianId));

            directDedications.Insert(0, new MachineDirectDedicationDto
            {
                Id = Guid.Empty,
                TargetType = "person",
                TargetId = machine.PreferredTechnicianId,
                TargetName = machine.PreferredTechnicianName ?? machine.PreferredTechnicianId,
                Technology = "General",
                IsTechnologySpecific = false,
                IsGroupMemberOverride = matchedOverrideGroup != null,
                OverriddenGroupName = matchedOverrideGroup?.Name,
                AssignedAt = DateTimeOffset.UtcNow
            });
        }

        // Backward compatibility: Populate DedicatedPerson and DedicatedGroup
        var primaryPerson = directDedications.FirstOrDefault(d => d.TargetType == "person");
        DedicatedPersonDto? dedicatedPerson = primaryPerson != null ? new DedicatedPersonDto
        {
            UserId = primaryPerson.TargetId,
            UserName = primaryPerson.TargetName,
            Email = primaryPerson.TargetEmail,
            Source = "rule",
            Technology = primaryPerson.Technology,
            IsGroupMemberOverride = primaryPerson.IsGroupMemberOverride,
            OverriddenGroupName = primaryPerson.OverriddenGroupName
        } : null;

        var primaryGroup = directDedications.FirstOrDefault(d => d.TargetType == "group");
        DedicatedGroupDto? dedicatedGroup = null;
        if (primaryGroup != null)
        {
            var grp = personnelGroups.FirstOrDefault(g => g.Id.ToString() == primaryGroup.TargetId);
            dedicatedGroup = new DedicatedGroupDto
            {
                GroupId = grp?.Id ?? (Guid.TryParse(primaryGroup.TargetId, out var gid) ? gid : Guid.Empty),
                GroupName = primaryGroup.TargetName,
                Discipline = grp?.Discipline.ToString() ?? primaryGroup.Technology,
                Technology = primaryGroup.Technology,
                MemberCount = grp?.Members.Count ?? 0,
                MemberNames = grp?.Members.Select(m => m.UserName ?? m.UserId).ToList() ?? new()
            };
        }

        // Inherited from machine group hierarchy
        var inheritedList = new List<InheritedDedicationDto>();
        var hierarchyGroups = new List<(MachineGroup? Group, string Type)>
        {
            (machine.SubLineGroup, "SubLine"),
            (machine.LineGroup, "Line"),
            (machine.ProjectGroup, "Project"),
            (machine.BusinessUnitGroup, "BusinessUnit")
        };

        foreach (var (grp, grpType) in hierarchyGroups.Where(h => h.Group != null))
        {
            if (!string.IsNullOrWhiteSpace(grp!.LeadEngineerId))
            {
                inheritedList.Add(new InheritedDedicationDto
                {
                    MachineGroupId = grp.Id,
                    MachineGroupName = grp.Name,
                    GroupType = grpType,
                    DedicatedPerson = new DedicatedPersonDto
                    {
                        UserId = grp.LeadEngineerId,
                        UserName = grp.LeadEngineerName ?? grp.LeadEngineerId,
                        Source = "group_lead"
                    }
                });
            }
        }

        // Technological Groups (automatic dedication + per-technology superseding)
        var techDedications = new List<TechnologicalGroupDedicationDto>();
        var seenGroupIds = new HashSet<Guid>();
        foreach (var tech in techList)
        {
            var matchingGroups = personnelGroups.Where(g =>
                (string.Equals(g.Discipline.ToString(), tech, StringComparison.OrdinalIgnoreCase) ||
                 tech.Contains(g.Discipline.ToString(), StringComparison.OrdinalIgnoreCase) ||
                 g.Name.Contains(tech, StringComparison.OrdinalIgnoreCase) ||
                 tech.Contains(g.Name, StringComparison.OrdinalIgnoreCase) ||
                 (g.Description != null && g.Description.Contains(tech, StringComparison.OrdinalIgnoreCase))) &&
                !seenGroupIds.Contains(g.Id)).ToList();

            foreach (var tg in matchingGroups)
            {
                seenGroupIds.Add(tg.Id);
                var overridingPerson = directDedications.FirstOrDefault(d =>
                    d.TargetType == "person" &&
                    (string.Equals(d.Technology, tech, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(d.Technology, "General", StringComparison.OrdinalIgnoreCase)) &&
                    tg.Members.Any(m => m.UserId == d.TargetId));

                bool isSuperseded = overridingPerson != null;
                techDedications.Add(new TechnologicalGroupDedicationDto
                {
                    GroupId = tg.Id,
                    GroupName = tg.Name,
                    Technology = tech,
                    IsAutomaticallyDedicated = true,
                    IsSuperseded = isSuperseded,
                    SupersededByUserId = isSuperseded ? overridingPerson!.TargetId : null,
                    SupersededByUserName = isSuperseded ? overridingPerson!.TargetName : null,
                    MemberUserIds = tg.Members.Select(m => m.UserId).ToList(),
                    MemberNames = tg.Members.Select(m => m.UserName ?? m.UserId).ToList()
                });
            }
        }

        return new MachineDedicationsDto
        {
            MachineId = machine.Id,
            MachineName = machine.Name,
            CustomIdentifier = machine.CustomIdentifier,
            Technologies = techList,
            DirectDedications = directDedications,
            DedicatedPerson = dedicatedPerson,
            DedicatedGroup = dedicatedGroup,
            InheritedDedications = inheritedList,
            TechnologicalGroupDedications = techDedications
        };
    }

    public Task<MachineDedicationsDto> DedicateToMachineAsync(Guid machineId, DedicationAssignmentRequest request, CancellationToken cancellationToken = default)
        => DedicateToMachineAsync(machineId.ToString(), request, cancellationToken);

    public async Task<MachineDedicationsDto> DedicateToMachineAsync(string machineIdentifier, DedicationAssignmentRequest request, CancellationToken cancellationToken = default)
    {
        // Never auto-create machines from a dedication request: an unknown identifier is a client error.
        var machine = await FindMachineByIdentifierAsync(machineIdentifier, cancellationToken)
            ?? throw new KeyNotFoundException($"Machine '{machineIdentifier}' was not found.");
        // The machine row (PreferredTechnicianId) is changed below: global machines are read-only for tenants.
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);

        if (string.IsNullOrWhiteSpace(request.TargetId))
            throw new ArgumentException("A dedication target id is required.", nameof(request));

        string targetTech = string.IsNullOrWhiteSpace(request.Technology) ? "General" : request.Technology.Trim();
        string targetType = string.Equals(request.TargetType, "group", StringComparison.OrdinalIgnoreCase) ? "group" : "person";

        var existingRule = await _context.TechnicianRules
            .FirstOrDefaultAsync(r => r.ScopeType == "machine" &&
                                      r.TargetId == machine.Id.ToString() &&
                                      ((targetTech == "General" && (string.IsNullOrEmpty(r.CategoryFilter) || r.CategoryFilter == "General")) ||
                                       r.CategoryFilter == targetTech), cancellationToken);

        if (existingRule != null)
        {
            TenantWriteScope.EnsureMayChange(_context, existingRule.OrganizationId);
            existingRule.TechnicianId = request.TargetId;
            existingRule.TechnicianName = request.TargetName;
            existingRule.TechnicianEmail = request.TargetEmail;
            existingRule.CategoryFilter = targetTech;
            existingRule.AssignedByRole = targetType;
        }
        else
        {
            _context.TechnicianRules.Add(new TechnicianRule
            {
                Id = Guid.NewGuid(),
                // A tenant's dedication is its own; a platform administrator's follows the machine.
                OrganizationId = TenantWriteScope.OwnerForNewRow(_context, machine.OrganizationId),
                Name = $"Dedication_{machine.Name}_{targetTech}_{request.TargetName}",
                ScopeType = "machine",
                TargetId = machine.Id.ToString(),
                CategoryFilter = targetTech,
                AssignedByRole = targetType,
                TechnicianId = request.TargetId,
                TechnicianName = request.TargetName,
                TechnicianEmail = request.TargetEmail,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        if (targetType == "person")
        {
            if (targetTech == "General" || string.IsNullOrWhiteSpace(machine.PreferredTechnicianId))
            {
                machine.PreferredTechnicianId = request.TargetId;
                machine.PreferredTechnicianName = request.TargetName;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        return await GetMachineDedicationsAsync(machine.Id, cancellationToken);
    }

    public Task<bool> RemoveMachineDedicationAsync(Guid machineId, string? targetId = null, string? technology = null, CancellationToken cancellationToken = default)
        => RemoveMachineDedicationAsync(machineId.ToString(), targetId, technology, cancellationToken);

    public async Task<bool> RemoveMachineDedicationAsync(string machineIdentifier, string? targetId = null, string? technology = null, CancellationToken cancellationToken = default)
    {
        var machine = await FindMachineByIdentifierAsync(machineIdentifier, cancellationToken);
        if (machine == null) return false;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);

        var query = _context.TechnicianRules
            .Where(r => r.ScopeType == "machine" && r.TargetId == machine.Id.ToString());

        if (!string.IsNullOrWhiteSpace(targetId))
        {
            query = query.Where(r => r.TechnicianId == targetId);
        }

        if (!string.IsNullOrWhiteSpace(technology))
        {
            query = query.Where(r => r.CategoryFilter == technology || (technology == "General" && string.IsNullOrEmpty(r.CategoryFilter)));
        }

        var rulesToRemove = await query.ToListAsync(cancellationToken);
        foreach (var rule in rulesToRemove) TenantWriteScope.EnsureMayChange(_context, rule.OrganizationId);
        if (rulesToRemove.Count > 0)
        {
            _context.TechnicianRules.RemoveRange(rulesToRemove);
        }

        // If targetId is null (remove all) or targetId matches PreferredTechnicianId, synchronize PreferredTechnicianId
        if (string.IsNullOrWhiteSpace(targetId) || machine.PreferredTechnicianId == targetId)
        {
            var remainingRules = await _context.TechnicianRules
                .Where(r => r.ScopeType == "machine" && r.TargetId == machine.Id.ToString() && !rulesToRemove.Select(x => x.Id).Contains(r.Id))
                .ToListAsync(cancellationToken);

            var remainingPerson = remainingRules.FirstOrDefault(r => string.IsNullOrEmpty(r.AssignedByRole) || r.AssignedByRole == "person");
            if (remainingPerson != null)
            {
                machine.PreferredTechnicianId = remainingPerson.TechnicianId;
                machine.PreferredTechnicianName = remainingPerson.TechnicianName;
            }
            else
            {
                machine.PreferredTechnicianId = null;
                machine.PreferredTechnicianName = null;
            }
        }

        await _context.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<UserDedicationsDto> GetUserDedicationsAsync(string userId, CancellationToken cancellationToken = default)
    {
        var allMachines = await _context.Machines.AsNoTracking().ToListAsync(cancellationToken);
        var allMachineGroups = await _context.MachineGroups.AsNoTracking().ToListAsync(cancellationToken);
        var techRules = await _context.TechnicianRules.AsNoTracking().ToListAsync(cancellationToken);
        var personnelGroups = await _context.PersonnelGroups.AsNoTracking().Include(g => g.Members).ToListAsync(cancellationToken);

        var userMachineRules = techRules
            .Where(r => r.ScopeType == "machine" && r.TechnicianId == userId)
            .ToList();

        var directlyDedicatedMachines = new List<DedicatedMachineItemDto>();
        var seenMachineTechs = new HashSet<string>();

        foreach (var rule in userMachineRules)
        {
            var m = allMachines.FirstOrDefault(x => x.Id.ToString() == rule.TargetId);
            if (m == null) continue;

            string tech = string.IsNullOrWhiteSpace(rule.CategoryFilter) ? "General" : rule.CategoryFilter;
            string key = $"{m.Id}_{tech}";
            if (!seenMachineTechs.Add(key)) continue;

            var userTechGroups = personnelGroups.Where(g => g.Members.Any(mem => mem.UserId == userId)).ToList();
            var effectiveTechs = GetEffectiveTechnologies(m);

            var overriddenGroup = userTechGroups.FirstOrDefault(g =>
                string.Equals(tech, "General", StringComparison.OrdinalIgnoreCase)
                    ? effectiveTechs.Any(t => string.Equals(g.Discipline.ToString(), t, StringComparison.OrdinalIgnoreCase) ||
                                              g.Name.Contains(t, StringComparison.OrdinalIgnoreCase))
                    : string.Equals(g.Discipline.ToString(), tech, StringComparison.OrdinalIgnoreCase) ||
                      g.Name.Contains(tech, StringComparison.OrdinalIgnoreCase) ||
                      tech.Contains(g.Discipline.ToString(), StringComparison.OrdinalIgnoreCase));

            directlyDedicatedMachines.Add(new DedicatedMachineItemDto
            {
                MachineId = m.Id,
                MachineName = m.Name,
                CustomIdentifier = m.CustomIdentifier,
                MachineType = m.MachineType,
                Technology = tech,
                SupersedesTechnologicalGroup = overriddenGroup != null,
                SupersededGroupName = overriddenGroup?.Name
            });
        }

        var seenMachineIds = new HashSet<Guid>(userMachineRules.Select(r => Guid.TryParse(r.TargetId, out var g) ? g : Guid.Empty));

        foreach (var m in allMachines.Where(x => x.PreferredTechnicianId == userId && !seenMachineIds.Contains(x.Id)))
        {
            string key = $"{m.Id}_General";
            if (!seenMachineTechs.Add(key)) continue;

            var userTechGroups = personnelGroups.Where(g => g.Members.Any(mem => mem.UserId == userId)).ToList();
            var effectiveTechs = GetEffectiveTechnologies(m);

            var overriddenGroup = userTechGroups.FirstOrDefault(g =>
                effectiveTechs.Any(t => string.Equals(g.Discipline.ToString(), t, StringComparison.OrdinalIgnoreCase) ||
                                        g.Name.Contains(t, StringComparison.OrdinalIgnoreCase)));

            directlyDedicatedMachines.Add(new DedicatedMachineItemDto
            {
                MachineId = m.Id,
                MachineName = m.Name,
                CustomIdentifier = m.CustomIdentifier,
                MachineType = m.MachineType,
                Technology = "General",
                SupersedesTechnologicalGroup = overriddenGroup != null,
                SupersededGroupName = overriddenGroup?.Name
            });
        }

        var dedicatedGroups = allMachineGroups
            .Where(mg => mg.LeadEngineerId == userId)
            .Select(mg => new DedicatedMachineGroupItemDto
            {
                GroupId = mg.Id,
                GroupName = mg.Name,
                GroupType = mg.GroupType.ToString(),
                MachineCount = mg.GetMachineIds().Count
            }).ToList();

        var userGroups = personnelGroups.Where(g => g.Members.Any(m => m.UserId == userId)).ToList();
        var coverageList = new List<UserTechnologicalCoverageDto>();

        foreach (var g in userGroups)
        {
            string techKey = g.Discipline.ToString();
            var coveredMachines = allMachines
                .Where(m =>
                {
                    var mTechs = GetEffectiveTechnologies(m);
                    return mTechs.Any(t => string.Equals(t, techKey, StringComparison.OrdinalIgnoreCase) ||
                                           t.Contains(techKey, StringComparison.OrdinalIgnoreCase) ||
                                           techKey.Contains(t, StringComparison.OrdinalIgnoreCase));
                })
                .Select(m =>
                {
                    bool isSuperseded = directlyDedicatedMachines.Any(d => d.MachineId == m.Id &&
                        (string.Equals(d.Technology, techKey, StringComparison.OrdinalIgnoreCase) || string.Equals(d.Technology, "General", StringComparison.OrdinalIgnoreCase)));
                    return new DedicatedMachineItemDto
                    {
                        MachineId = m.Id,
                        MachineName = m.Name,
                        CustomIdentifier = m.CustomIdentifier,
                        MachineType = m.MachineType,
                        Technology = techKey,
                        SupersedesTechnologicalGroup = isSuperseded,
                        SupersededGroupName = g.Name
                    };
                }).ToList();

            coverageList.Add(new UserTechnologicalCoverageDto
            {
                GroupId = g.Id,
                GroupName = g.Name,
                Technology = techKey,
                CoveredMachines = coveredMachines
            });
        }

        return new UserDedicationsDto
        {
            UserId = userId,
            UserName = userId,
            DirectlyDedicatedMachines = directlyDedicatedMachines,
            DedicatedMachineGroups = dedicatedGroups,
            TechnologicalCoverage = coverageList
        };
    }

    public Task<bool> DedicateUserToMachineAsync(string userId, Guid machineId, string? technology = null, CancellationToken cancellationToken = default)
        => DedicateUserToMachineAsync(userId, machineId.ToString(), technology, cancellationToken);

    public async Task<bool> DedicateUserToMachineAsync(string userId, string machineIdentifier, string? technology = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await DedicateToMachineAsync(machineIdentifier, new DedicationAssignmentRequest
            {
                TargetType = "person",
                TargetId = userId,
                TargetName = userId,
                Technology = technology
            }, cancellationToken);
            return true;
        }
        catch (KeyNotFoundException)
        {
            return false;
        }
    }

    public Task<bool> RemoveUserDedicationFromMachineAsync(string userId, Guid machineId, string? technology = null, CancellationToken cancellationToken = default)
        => RemoveUserDedicationFromMachineAsync(userId, machineId.ToString(), technology, cancellationToken);

    public async Task<bool> RemoveUserDedicationFromMachineAsync(string userId, string machineIdentifier, string? technology = null, CancellationToken cancellationToken = default)
    {
        return await RemoveMachineDedicationAsync(machineIdentifier, targetId: userId, technology: technology, cancellationToken: cancellationToken);
    }
}
