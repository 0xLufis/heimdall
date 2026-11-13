namespace App.Backend.Api.Dtos;

using System.Text.Json;
using App.Shared.Entities;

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
    public string ErrorCode { get; set; } = string.Empty;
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
        return null;
    }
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

/// <summary>Result of a bulk import.</summary>
public sealed record TicketErrorTemplateImportResultDto(int Created, int Updated, IReadOnlyList<string> Rejected);
