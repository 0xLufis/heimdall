namespace Heimdall.Backend.Api.Dtos;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Heimdall.Contracts.Enums;
using Heimdall.Shared.Entities;

/// <summary>
/// Create / replace body of a machine group (<c>POST</c>, <c>PUT api/v1/MachineGroup</c>). Only the
/// group's own columns are bindable (no id, timestamps or navigation graph). Members and machine types
/// are accepted as arrays (<c>machineIds</c>, <c>machineTypes</c>) or, as the entity stores them, JSON
/// strings (<c>machineIdsJson</c>, <c>machineTypesJson</c>); the array wins when both are sent.
/// <c>groupType</c> takes the enum name or its number.
/// </summary>
public class MachineGroupWriteDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid? ParentId { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public string? LeadEngineerId { get; set; }
    public string? LeadEngineerName { get; set; }

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MachineGroupType GroupType { get; set; } = MachineGroupType.Manual;

    public string? InterfaceContract { get; set; }
    public string? TechnologyKey { get; set; }

    /// <summary>Explicit members; null keeps them (PUT) or creates none (POST).</summary>
    public List<Guid>? MachineIds { get; set; }
    public string? MachineIdsJson { get; set; }
    public List<string>? MachineTypes { get; set; }
    public string? MachineTypesJson { get; set; }

    /// <summary>Owning organization; honoured only from platform administrators (empty = platform-managed).</summary>
    public string? OrganizationId { get; set; }

    /// <summary>
    /// The explicit member list this body asks for, or null when it names none. Throws
    /// <see cref="JsonException"/> on a malformed <see cref="MachineIdsJson"/>.
    /// </summary>
    public List<Guid>? RequestedMembers() =>
        MachineIds ?? (string.IsNullOrWhiteSpace(MachineIdsJson) ? null : JsonSerializer.Deserialize<List<Guid>>(MachineIdsJson) ?? new List<Guid>());

    /// <summary>The group's own columns (members are applied separately, see <see cref="RequestedMembers"/>).</summary>
    public MachineGroup ToEntity() => new()
    {
        Name = Name?.Trim() ?? string.Empty,
        Description = Description,
        ParentId = ParentId,
        Color = Color,
        Icon = Icon,
        LeadEngineerId = LeadEngineerId,
        LeadEngineerName = LeadEngineerName,
        GroupType = GroupType,
        InterfaceContract = InterfaceContract,
        TechnologyKey = TechnologyKey,
        MachineTypesJson = MachineTypes != null ? JsonSerializer.Serialize(MachineTypes) : MachineTypesJson,
        OrganizationId = OrganizationId
    };
}

/// <summary>Body of <c>POST api/v1/MachineGroup/{id}/members</c>.</summary>
public sealed class MachineGroupMembersDto
{
    public List<Guid> MachineIds { get; set; } = new();
}

/// <summary>
/// A machine group as the API returns it: the entity's columns plus <see cref="MachineIds"/>, the
/// explicit members from both stores (<c>machine_ids_json</c> and <c>machine_group_memberships</c>).
/// </summary>
public sealed class MachineGroupDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public Guid? ParentId { get; init; }
    public string? Color { get; init; }
    public string? Icon { get; init; }
    public string? LeadEngineerId { get; init; }
    public string? LeadEngineerName { get; init; }
    /// <summary>Enum number (the wire format the BFF maps); <see cref="GroupTypeName"/> carries the name.</summary>
    public MachineGroupType GroupType { get; init; }
    public string GroupTypeName { get; init; } = string.Empty;
    public string? InterfaceContract { get; init; }
    public string? TechnologyKey { get; init; }
    public List<Guid> MachineIds { get; init; } = new();
    public string MachineIdsJson { get; init; } = "[]";
    public string? MachineTypesJson { get; init; }
    public string? OrganizationId { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }

    public static MachineGroupDto From(MachineGroup g) => new()
    {
        Id = g.Id,
        Name = g.Name,
        Description = g.Description,
        ParentId = g.ParentId,
        Color = g.Color,
        Icon = g.Icon,
        LeadEngineerId = g.LeadEngineerId,
        LeadEngineerName = g.LeadEngineerName,
        GroupType = g.GroupType,
        GroupTypeName = g.GroupType.ToString(),
        InterfaceContract = g.InterfaceContract,
        TechnologyKey = g.TechnologyKey,
        MachineIds = g.GetMachineIds(),
        MachineIdsJson = JsonSerializer.Serialize(g.GetMachineIds()),
        MachineTypesJson = g.MachineTypesJson,
        OrganizationId = g.OrganizationId,
        CreatedAt = g.CreatedAt,
        UpdatedAt = g.UpdatedAt
    };
}
