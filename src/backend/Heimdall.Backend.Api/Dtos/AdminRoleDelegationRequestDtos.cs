namespace Heimdall.Backend.Api.Dtos;

// Request / response types of AdminRoleDelegationController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Response of <c>GET api/v1/systemsettings/admin-role-delegation/effective</c>.</summary>
public sealed class EffectiveAdminRoleDelegationDto
{
    public bool HeimdallAdminIsPseudoItAdmin { get; init; }
    public bool AllowEngineeringAdminUserCreation { get; init; }
    /// <summary>The caller is a Heimdall administrator and currently receives the IT administrator roles.</summary>
    public bool PseudoItAdminAppliesToCaller { get; init; }
    /// <summary>The caller is an engineering administrator and may currently create users.</summary>
    public bool UserCreationAppliesToCaller { get; init; }
}
