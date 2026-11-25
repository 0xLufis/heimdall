namespace Heimdall.Infrastructure.Services.ErrorCatalog;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Heimdall.Shared.Entities;

/// <summary>
/// The versioned content of an error definition (<see cref="TicketErrorTemplate"/>): everything an edit or import
/// can change. Its canonical JSON (object keys sorted, compact) is what a <see cref="TicketErrorTemplateVersion"/>
/// stores and hashes, so "did this import change anything?" is a hash comparison.
/// </summary>
public sealed record ErrorDefinitionContent
{
    public string ErrorCode { get; init; } = string.Empty;
    public int? NumericCode { get; init; }
    public string Category { get; init; } = TicketErrorTemplateCategories.Error;
    public string ErrorGroup { get; init; } = "General";
    public string ShortDescription { get; init; } = string.Empty;
    public string DetailedDescription { get; init; } = string.Empty;
    public string TargetKanbanState { get; init; } = "Open";
    public string? ExternalEscalationTarget { get; init; }
    public List<string> DefaultTags { get; init; } = new();
    public List<string> SampleTelemetryKeys { get; init; } = new();
    public List<string> AffectedMachineTypes { get; init; } = new();
    public List<string> AssignedTechnologies { get; init; } = new();
    public List<string> AssignedMachineGroups { get; init; } = new();
    public List<string> AssignedMachineIds { get; init; } = new();
    /// <summary>Example PLC function-block state (any JSON), compared structurally.</summary>
    public JsonNode? SampleFbState { get; init; }

    public static ErrorDefinitionContent From(TicketErrorTemplate t) => new()
    {
        ErrorCode = t.ErrorCode,
        NumericCode = t.NumericCode,
        Category = t.Category,
        ErrorGroup = t.ErrorGroup,
        ShortDescription = t.ShortDescription,
        DetailedDescription = t.DetailedDescription,
        TargetKanbanState = t.TargetKanbanState,
        ExternalEscalationTarget = t.ExternalEscalationTarget,
        DefaultTags = t.DefaultTags.ToList(),
        SampleTelemetryKeys = t.SampleTelemetryKeys.ToList(),
        AffectedMachineTypes = t.AffectedMachineTypes.ToList(),
        AssignedTechnologies = t.AssignedTechnologies.ToList(),
        AssignedMachineGroups = t.AssignedMachineGroups.ToList(),
        AssignedMachineIds = t.AssignedMachineIds.ToList(),
        SampleFbState = ParseOrNull(t.SampleFbStateJson)
    };

    /// <summary>
    /// Reads a stored snapshot (<see cref="TicketErrorTemplateVersion.ContentJson"/>), whatever its key order or
    /// spacing (rows written by the versioning migration come from <c>jsonb_build_object</c>).
    /// </summary>
    public static ErrorDefinitionContent FromJson(string? json)
    {
        if (ParseOrNull(json) is not JsonObject o) return new ErrorDefinitionContent();
        static List<string> List(JsonNode? n) => n is JsonArray a ? a.Select(x => x?.ToString() ?? string.Empty).ToList() : new List<string>();
        static string? Str(JsonNode? n) => n == null ? null : n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : n.ToJsonString();
        static int? Int(JsonNode? n) => n != null && n.GetValueKind() == JsonValueKind.Number ? n.GetValue<int>() : null;
        JsonNode? Get(string key) => o.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)).Value;
        var sample = Get("sampleFbState");
        return new ErrorDefinitionContent
        {
            ErrorCode = Str(Get("errorCode")) ?? string.Empty,
            NumericCode = Int(Get("numericCode")),
            Category = Str(Get("category")) ?? TicketErrorTemplateCategories.Error,
            ErrorGroup = Str(Get("errorGroup")) ?? "General",
            ShortDescription = Str(Get("shortDescription")) ?? string.Empty,
            DetailedDescription = Str(Get("detailedDescription")) ?? string.Empty,
            TargetKanbanState = Str(Get("targetKanbanState")) ?? "Open",
            ExternalEscalationTarget = Str(Get("externalEscalationTarget")),
            DefaultTags = List(Get("defaultTags")),
            SampleTelemetryKeys = List(Get("sampleTelemetryKeys")),
            AffectedMachineTypes = List(Get("affectedMachineTypes")),
            AssignedTechnologies = List(Get("assignedTechnologies")),
            AssignedMachineGroups = List(Get("assignedMachineGroups")),
            AssignedMachineIds = List(Get("assignedMachineIds")),
            // A JSON string holding JSON (a text column snapshot) is unwrapped.
            SampleFbState = sample is JsonValue v && v.GetValueKind() == JsonValueKind.String ? ParseOrNull(v.GetValue<string>()) : sample?.DeepClone()
        };
    }

    /// <summary>Compact JSON with object keys sorted (recursively): equal content, equal string.</summary>
    public string ToCanonicalJson()
    {
        static JsonArray Arr(IEnumerable<string> values) => new(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
        var o = new JsonObject
        {
            ["affectedMachineTypes"] = Arr(AffectedMachineTypes),
            ["assignedMachineGroups"] = Arr(AssignedMachineGroups),
            ["assignedMachineIds"] = Arr(AssignedMachineIds),
            ["assignedTechnologies"] = Arr(AssignedTechnologies),
            ["category"] = Category,
            ["defaultTags"] = Arr(DefaultTags),
            ["detailedDescription"] = DetailedDescription,
            ["errorCode"] = ErrorCode,
            ["errorGroup"] = ErrorGroup,
            ["externalEscalationTarget"] = ExternalEscalationTarget,
            ["numericCode"] = NumericCode,
            ["sampleFbState"] = Canonical(SampleFbState),
            ["sampleTelemetryKeys"] = Arr(SampleTelemetryKeys),
            ["shortDescription"] = ShortDescription,
            ["targetKanbanState"] = TargetKanbanState
        };
        return o.ToJsonString();
    }

    /// <summary>SHA-256 (lower-case hex) of <see cref="ToCanonicalJson"/>.</summary>
    public string Hash() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ToCanonicalJson()))).ToLowerInvariant();

    private static JsonNode? Canonical(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Canonical(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Canonical).ToArray()),
        _ => node.DeepClone()
    };

    private static JsonNode? ParseOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonNode.Parse(json); }
        catch (JsonException) { return null; }
    }
}
