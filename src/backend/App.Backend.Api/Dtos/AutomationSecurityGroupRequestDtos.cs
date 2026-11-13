using App.Shared.Entities;

namespace App.Backend.Api.Dtos;

// Request / response types of AutomationSecurityGroupController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Response of <c>GET api/v1/automation/security-groups/mappings</c>.</summary>
public sealed class AutomationMappingListDto
{
    public int Count { get; init; }
    /// <summary>Id of the key that made the call.</summary>
    public string KeyId { get; init; } = string.Empty;
    public IReadOnlyList<SecurityGroupMapping> Data { get; init; } = Array.Empty<SecurityGroupMapping>();
}

/// <summary>Response of <c>POST api/v1/automation/security-groups/mappings</c>.</summary>
public sealed class AutomationMappingWriteResultDto
{
    /// <summary>True when a new mapping was created, false when an existing one was updated.</summary>
    public bool Created { get; init; }
    public string KeyId { get; init; } = string.Empty;
    public SecurityGroupMapping Mapping { get; init; } = new();
}
