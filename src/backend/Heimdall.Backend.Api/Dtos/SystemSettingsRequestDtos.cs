namespace Heimdall.Backend.Api.Dtos;

// Request / response types of SystemSettingsController (moved out of the controller file; JSON shapes unchanged).

#if HEIMDALL_DEV
// Dev-only request (HEIMDALL_DEV): not in release builds.
public class DevOverrideSettingDto
{
    public string Key { get; set; } = string.Empty;
    public string Category { get; set; } = string.Empty;
    public string ValueJson { get; set; } = "{}";
}
#endif

public class UpdateSettingDto
{
    public string ValueJson { get; set; } = "{}";
}

/// <summary>Master policy to push; the backend signs it (a client-supplied signature is not accepted).</summary>
public class PushMasterPolicyDto
{
    public string PolicyJson { get; set; } = "{}";
    /// <summary>Target organization; defaults to the caller's active organization.</summary>
    public string? OrganizationId { get; set; }
    /// <summary>Explicit opt-in to push to every organization's agents (ignores <see cref="OrganizationId"/>).</summary>
    public bool AllOrganizations { get; set; }
}

public class MfaPolicyDto
{
    public bool Enabled { get; set; } = true;
    public string DefaultThreshold { get; set; } = "7d";
    public List<MfaGroupRuleDto> Rules { get; set; } = new();
}

public class MfaGroupRuleDto
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string TargetType { get; set; } = "role";
    public string TargetName { get; set; } = string.Empty;
    public bool ForceMfa { get; set; } = true;
    public string TimeoutThreshold { get; set; } = "7d";
    public int? CustomDays { get; set; }
    public string? Description { get; set; }
}

public class MfaEvaluationRequestDto
{
    public string? Role { get; set; }
    public List<string>? Groups { get; set; }
    public DateTimeOffset? LastMfaAt { get; set; }
}

public class MfaEvaluationResultDto
{
    public bool MfaRequired { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? MatchedRuleTarget { get; set; }
    public string? AppliedThreshold { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public bool IsExpired { get; set; }
}
