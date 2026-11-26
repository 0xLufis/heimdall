namespace Heimdall.Backend.Api.Dtos;

using System.Text.Json;
using Heimdall.Shared.Entities;

/// <summary>Example PLC function-block state of a ticket error template.</summary>
public sealed class SampleFbStateDto
{
    public string BlockName { get; set; } = string.Empty;
    public string State { get; set; } = string.Empty;
    public string? SubState { get; set; }
    public string? ErrorCode { get; set; }
}

/// <summary>
/// A ticket error template (<c>api/v1/ticket-templates</c>), field-compatible with the BFF's former
/// <c>ServerErrorTemplate</c> (id is a GUID; <see cref="OrganizationId"/> added).
/// </summary>
public sealed class TicketErrorTemplateDto
{
    public Guid Id { get; set; }
    public string Category { get; set; } = TicketErrorTemplateCategories.Error;
    public string ErrorGroup { get; set; } = "General";
    /// <summary>Symbolic error name (PLC enum name), unique per organization.</summary>
    public string ErrorCode { get; set; } = string.Empty;
    /// <summary>Numeric error code the PLC reports; optional, unique per organization.</summary>
    public int? NumericCode { get; set; }
    /// <summary>Latest version of the definition (read-only; bumped automatically when the content changes).</summary>
    public int CurrentVersion { get; set; }
    /// <summary>SHA-256 of the current content (read-only).</summary>
    public string? ContentHash { get; set; }
    public string ShortDescription { get; set; } = string.Empty;
    public string DetailedDescription { get; set; } = string.Empty;
    public string TargetKanbanState { get; set; } = "Open";
    public string? ExternalEscalationTarget { get; set; }
    public List<string> DefaultTags { get; set; } = new();
    public SampleFbStateDto? SampleFbState { get; set; }
    public List<string> SampleTelemetryKeys { get; set; } = new();
    public List<string> AffectedMachineTypes { get; set; } = new();
    public List<string> AssignedTechnologies { get; set; } = new();
    public List<string> AssignedMachineGroups { get; set; } = new();
    public List<string> AssignedMachineIds { get; set; } = new();
    /// <summary>Owning organization; null = shared. Only platform administrators choose it.</summary>
    public string? OrganizationId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static TicketErrorTemplateDto From(TicketErrorTemplate t) => new()
    {
        Id = t.Id,
        Category = t.Category,
        ErrorGroup = t.ErrorGroup,
        ErrorCode = t.ErrorCode,
        NumericCode = t.NumericCode,
        CurrentVersion = t.CurrentVersion,
        ContentHash = t.ContentHash,
        ShortDescription = t.ShortDescription,
        DetailedDescription = t.DetailedDescription,
        TargetKanbanState = t.TargetKanbanState,
        ExternalEscalationTarget = t.ExternalEscalationTarget,
        DefaultTags = t.DefaultTags,
        SampleFbState = string.IsNullOrEmpty(t.SampleFbStateJson) ? null : JsonSerializer.Deserialize<SampleFbStateDto>(t.SampleFbStateJson, Json),
        SampleTelemetryKeys = t.SampleTelemetryKeys,
        AffectedMachineTypes = t.AffectedMachineTypes,
        AssignedTechnologies = t.AssignedTechnologies,
        AssignedMachineGroups = t.AssignedMachineGroups,
        AssignedMachineIds = t.AssignedMachineIds,
        OrganizationId = t.OrganizationId,
        UpdatedAt = t.UpdatedAt
    };

    /// <summary>Copies the editable fields onto <paramref name="t"/> (not the id or organization).</summary>
    public void ApplyTo(TicketErrorTemplate t)
    {
        static List<string> Clean(IEnumerable<string>? values, int max) =>
            (values ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct().Take(max).ToList();

        t.Category = TicketErrorTemplateCategories.All.FirstOrDefault(c => string.Equals(c, Category?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? t.Category;
        t.ErrorGroup = string.IsNullOrWhiteSpace(ErrorGroup) ? "General" : ErrorGroup.Trim();
        t.ErrorCode = ErrorCode.Trim().ToUpperInvariant();
        t.NumericCode = NumericCode;
        t.ShortDescription = ShortDescription.Trim();
        t.DetailedDescription = DetailedDescription?.Trim() ?? string.Empty;
        t.TargetKanbanState = string.IsNullOrWhiteSpace(TargetKanbanState) ? "Open" : TargetKanbanState.Trim();
        t.ExternalEscalationTarget = string.IsNullOrWhiteSpace(ExternalEscalationTarget) ? null : ExternalEscalationTarget.Trim();
        t.DefaultTags = Clean(DefaultTags, MaxListItems);
        t.SampleTelemetryKeys = Clean(SampleTelemetryKeys, MaxListItems);
        t.AffectedMachineTypes = Clean(AffectedMachineTypes, MaxListItems);
        t.AssignedTechnologies = Clean(AssignedTechnologies, MaxListItems);
        t.AssignedMachineGroups = Clean(AssignedMachineGroups, MaxListItems);
        t.AssignedMachineIds = Clean(AssignedMachineIds, MaxListItems);
        t.SampleFbStateJson = SampleFbState == null ? null : JsonSerializer.Serialize(SampleFbState, Json);
    }

    /// <summary>Longest list kept per list field.</summary>
    public const int MaxListItems = 100;

    /// <summary>Null when valid, otherwise the problem.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ErrorCode) || string.IsNullOrWhiteSpace(ShortDescription) || string.IsNullOrWhiteSpace(Category))
            return "errorCode, shortDescription and category are required.";
        if (!TicketErrorTemplateCategories.All.Any(c => string.Equals(c, Category.Trim(), StringComparison.OrdinalIgnoreCase)))
            return $"category must be one of {string.Join(", ", TicketErrorTemplateCategories.All)}.";
        if (ErrorCode.Trim().Length > 64 || ShortDescription.Trim().Length > 255) return "errorCode (64) or shortDescription (255) is too long.";
        if (NumericCode is < 0) return "numericCode must not be negative.";
        if (!string.IsNullOrWhiteSpace(SampleFbState?.ErrorCode) && !IsIecIntegerLiteral(SampleFbState.ErrorCode.Trim()))
            return "sampleFbState.errorCode must be an IEC 61131-3 integer literal (e.g. 4012, 16#4330).";
        return null;
    }

    /// <summary>
    /// The PLC error word of <see cref="SampleFbStateDto.ErrorCode"/>: a decimal (optionally negative) or a
    /// <c>2#</c>, <c>8#</c>, <c>16#</c> based integer literal with single <c>_</c> separators, at most 40 characters.
    /// The TwinCAT export writes it into PLC source, so anything else could add declarations (review r10 D-5).
    /// </summary>
    public static bool IsIecIntegerLiteral(string value)
        => value.Length <= 40 && IecIntegerLiteral.IsMatch(value);

    private static readonly System.Text.RegularExpressions.Regex IecIntegerLiteral = new(
        "^(?:-?[0-9](?:_?[0-9])*|2#[01](?:_?[01])*|8#[0-7](?:_?[0-7])*|16#[0-9A-Fa-f](?:_?[0-9A-Fa-f])*)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
}

/// <summary>Answer of <c>GET api/v1/ticket-templates</c> (the BFF's former shape).</summary>
public sealed class TicketErrorTemplateListDto
{
    public List<TicketErrorTemplateDto> Templates { get; set; } = new();
    public int Total { get; set; }
    /// <summary>Categories and error groups over all visible templates (not only the filtered ones).</summary>
    public List<string> Categories { get; set; } = new();
    public List<string> ErrorGroups { get; set; } = new();
}

/// <summary>
/// Result of a bulk import: <c>Updated</c> existing definitions got a new version, <c>Unchanged</c> ones matched their
/// current version exactly; <c>CatalogRevision</c> is the catalog revision after the import.
/// </summary>
public sealed record TicketErrorTemplateImportResultDto(int Created, int Updated, IReadOnlyList<string> Rejected, int Unchanged = 0, int CatalogRevision = 0);

/// <summary>One immutable version of an error definition (<c>GET api/v1/ticket-templates/{id}/versions</c>).</summary>
public sealed class TicketErrorTemplateVersionDto
{
    public Guid DefinitionId { get; set; }
    public int Version { get; set; }
    public int CatalogRevision { get; set; }
    public string ErrorCode { get; set; } = string.Empty;
    public int? NumericCode { get; set; }
    public string Category { get; set; } = string.Empty;
    public string ErrorGroup { get; set; } = string.Empty;
    public string ShortDescription { get; set; } = string.Empty;
    public string? DetailedDescription { get; set; }
    public string ChangeKind { get; set; } = string.Empty;
    public bool IsRetired { get; set; }
    public string ContentHash { get; set; } = string.Empty;
    public DateTimeOffset ValidFrom { get; set; }
    public string? CreatedBy { get; set; }
    public string? OrganizationId { get; set; }

    public static TicketErrorTemplateVersionDto From(TicketErrorTemplateVersion v)
    {
        var content = Heimdall.Infrastructure.Services.ErrorCatalog.ErrorDefinitionContent.FromJson(v.ContentJson);
        return new()
        {
            DefinitionId = v.TemplateId,
            Version = v.Version,
            CatalogRevision = v.CatalogRevision,
            ErrorCode = v.ErrorCode,
            NumericCode = v.NumericCode,
            Category = v.Category,
            ErrorGroup = v.ErrorGroup,
            ShortDescription = v.ShortDescription,
            DetailedDescription = content.DetailedDescription,
            ChangeKind = v.ChangeKind,
            IsRetired = v.IsRetired,
            ContentHash = string.IsNullOrEmpty(v.ContentHash) ? content.Hash() : v.ContentHash,
            ValidFrom = v.ValidFrom,
            CreatedBy = v.CreatedBy,
            OrganizationId = v.OrganizationId
        };
    }
}

/// <summary>One revision of an error catalog.</summary>
public sealed record ErrorCatalogRevisionDto(int Revision, int ChangedDefinitions, string Source, string? CreatedBy, DateTimeOffset CreatedAt);

/// <summary>An error catalog's state (<c>GET api/v1/ticket-templates/catalog</c>): current revision and revision history.</summary>
public sealed class ErrorCatalogDto
{
    /// <summary>Owning organization; null = the shared catalog.</summary>
    public string? OrganizationId { get; set; }
    /// <summary>Current catalog revision (0: empty catalog); PLC programs and agents report it as <c>catalogVersion</c>.</summary>
    public int Revision { get; set; }
    public int Definitions { get; set; }
    /// <summary>Most recent first.</summary>
    public List<ErrorCatalogRevisionDto> Revisions { get; set; } = new();
}

/// <summary>Answer of <c>GET api/v1/ticket-templates/resolve</c>: what a ticket opened with that code would carry.</summary>
public sealed class ErrorResolutionDto
{
    public string Resolution { get; set; } = string.Empty;
    public Guid? DefinitionId { get; set; }
    public int? Version { get; set; }
    public int? CatalogRevision { get; set; }
    public TicketErrorTemplateVersionDto? Definition { get; set; }
}
