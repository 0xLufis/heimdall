namespace Heimdall.Contracts.Personnel;

using System;
using System.Collections.Generic;
using Heimdall.Contracts.Enums;

/// <summary>A member of a personnel group with the display data the grouping views show.</summary>
public class PersonnelGroupMemberDto
{
    public string UserId { get; set; } = string.Empty;
    public string? UserName { get; set; }
    public string? Email { get; set; }
    public string? Role { get; set; }
    public DateTimeOffset JoinedAt { get; set; }
}

/// <summary>Adds a user to a personnel group.</summary>
public class PersonnelGroupMemberRequest
{
    public string UserId { get; set; } = string.Empty;
    public string? UserName { get; set; }
}

/// <summary>Editable fields of a personnel group (name, description, discipline, shift pattern).</summary>
public class PersonnelGroupUpdateRequest
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public DelegationDiscipline Discipline { get; set; } = DelegationDiscipline.General;
    public string? ShiftPattern { get; set; }
}

/// <summary>
/// One personnel group with its members and everything it is dedicated to: the delegation recipes that
/// route work to it (and the machine groups those recipes cover) and the machines it is pinned to directly.
/// </summary>
public class PersonnelGroupDetailDto : PersonnelGroupDto
{
    public DateTimeOffset CreatedAt { get; set; }
    public List<PersonnelGroupRecipeDedicationDto> RecipeDedications { get; set; } = new();
    public List<PersonnelGroupMachineDedicationDto> MachineDedications { get; set; } = new();
}

/// <summary>A delegation recipe naming the group, and the role the group has in it.</summary>
public class PersonnelGroupRecipeDedicationDto
{
    public Guid RecipeId { get; set; }
    public string RecipeName { get; set; } = string.Empty;
    public DelegationDiscipline Discipline { get; set; }
    public bool IsActive { get; set; }
    /// <summary>"primary", "maintenance" or "escalation".</summary>
    public string Role { get; set; } = "maintenance";
    public string? Technology { get; set; }
    public List<DedicationMachineGroupRefDto> MachineGroups { get; set; } = new();
}

public class DedicationMachineGroupRefDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string GroupType { get; set; } = string.Empty;
}

/// <summary>A direct machine dedication (technician rule) of the whole group.</summary>
public class PersonnelGroupMachineDedicationDto
{
    public Guid RuleId { get; set; }
    public Guid MachineId { get; set; }
    public string MachineName { get; set; } = string.Empty;
    public string? CustomIdentifier { get; set; }
    public string Technology { get; set; } = "General";
}

/// <summary>
/// Who is dedicated to which machine group: the machine-group tree, the personnel groups and technicians,
/// and one cell per (machine group, target) pair that is covered, directly or inherited from an ancestor.
/// </summary>
public class DedicationMatrixDto
{
    public List<DedicationMatrixMachineGroupDto> MachineGroups { get; set; } = new();
    public List<DedicationMatrixPersonnelGroupDto> PersonnelGroups { get; set; } = new();
    public List<DedicationMatrixTechnicianDto> Technicians { get; set; } = new();
    public List<DedicationMatrixCellDto> Cells { get; set; } = new();
}

public class DedicationMatrixMachineGroupDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public Guid? ParentId { get; set; }
    public string GroupType { get; set; } = string.Empty;
    public string? OrganizationId { get; set; }
    public string? LeadEngineerId { get; set; }
    public string? LeadEngineerName { get; set; }
    public int DirectMachineCount { get; set; }
}

public class DedicationMatrixPersonnelGroupDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DelegationDiscipline Discipline { get; set; }
    public string? ShiftPattern { get; set; }
    public string? OrganizationId { get; set; }
    public List<string> MemberUserIds { get; set; } = new();
}

public class DedicationMatrixTechnicianDto
{
    public string UserId { get; set; } = string.Empty;
    public string UserName { get; set; } = string.Empty;
    public List<Guid> PersonnelGroupIds { get; set; } = new();
}

/// <summary>
/// A machine group covered by a personnel group ("group") or a technician ("person"). <see cref="IsDirect"/>
/// cells are set on the machine group itself; the others are inherited from
/// <see cref="SourceMachineGroupId"/>, the nearest ancestor with a direct dedication for the target.
/// </summary>
public class DedicationMatrixCellDto
{
    public Guid MachineGroupId { get; set; }
    public string TargetType { get; set; } = "group";
    public string TargetId { get; set; } = string.Empty;
    public string TargetName { get; set; } = string.Empty;
    public bool IsDirect { get; set; }
    public Guid SourceMachineGroupId { get; set; }
    public string SourceMachineGroupName { get; set; } = string.Empty;
    /// <summary>"recipe" (a delegation recipe) or "group_lead" (the machine group's lead engineer).</summary>
    public string Source { get; set; } = "recipe";
    public Guid? RecipeId { get; set; }
    public string? RecipeName { get; set; }
    public bool RecipeIsActive { get; set; } = true;
}

/// <summary>Dedicates a personnel group or a technician to a machine group (and so to everything below it).</summary>
public class MachineGroupDedicationRequest
{
    public Guid MachineGroupId { get; set; }
    /// <summary>"group" (personnel group id) or "person" (user id).</summary>
    public string TargetType { get; set; } = "group";
    public string TargetId { get; set; } = string.Empty;
    public string? TargetName { get; set; }
}
