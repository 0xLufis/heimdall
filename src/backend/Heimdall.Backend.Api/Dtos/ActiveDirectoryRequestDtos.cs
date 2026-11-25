namespace Heimdall.Backend.Api.Dtos;

// Request / response types of ActiveDirectoryController (moved out of the controller file; JSON shapes unchanged).

public class AdOrganizationalUnit
{
    public string OuPath { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public int VlanId { get; set; }
    public string VlanName { get; set; } = string.Empty;
    public string Subnet { get; set; } = string.Empty;
    public string Location { get; set; } = string.Empty;
    public string Purpose { get; set; } = string.Empty;
    public string MachineType { get; set; } = string.Empty;
    public int HostCount { get; set; }
    public List<AdCandidateHost> CandidateHosts { get; set; } = new();

    // IT Admin Governance & Approvals
    public string AccessLevel { get; set; } = "unapproved"; // "read_write", "read_only", "unapproved"
    public bool IsApproved { get; set; } = false;
    public string? ApprovedBy { get; set; }
    public DateTimeOffset? ApprovedAt { get; set; }
    public string? ApprovalNotes { get; set; }

    /// <summary>
    /// Organisation whose approval applies: the caller's own, or null for a global approval (set by a
    /// platform administrator), which a tenant can see but not change (it records its own instead).
    /// Null as well when the OU is unapproved.
    /// </summary>
    public string? OrganizationId { get; set; }
}

public class AdOuApprovalRequest
{
    public string OuPath { get; set; } = string.Empty;
    public string AccessLevel { get; set; } = "read_write"; // "read_write", "read_only", "unapproved"
    public string? Notes { get; set; }
}

public class AdCandidateHost
{
    public string Hostname { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string MachineIdentifier { get; set; } = string.Empty;
    public bool AlreadyImported { get; set; }
}

public class TagTemplateRule
{
    public string KeyTemplate { get; set; } = string.Empty;
    public string ValueTemplate { get; set; } = string.Empty;
}

public class AdImportPreviewRequest
{
    public List<string>? SelectedOuPaths { get; set; }
    public string? NamingPattern { get; set; }
    public Dictionary<string, string>? TagTemplates { get; set; }
    public List<TagTemplateRule>? TagRules { get; set; }
}

public class AdImportPreviewResponse
{
    public int TotalFound { get; set; }
    public int SelectedOusCount { get; set; }
    public List<AdHostPreviewItem> Preview { get; set; } = new();
}

public class AdHostPreviewItem
{
    public string Hostname { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string MachineIdentifier { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public int VlanId { get; set; }
    public string VlanName { get; set; } = string.Empty;
    public string Subnet { get; set; } = string.Empty;
    public string AdOuPath { get; set; } = string.Empty;
    public Dictionary<string, string> OuTags { get; set; } = new();
}

public class AdHostImportRequest
{
    public List<AdHostPreviewItem> Hosts { get; set; } = new();
}
