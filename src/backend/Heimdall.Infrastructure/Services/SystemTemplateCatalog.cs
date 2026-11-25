namespace Heimdall.Infrastructure.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Heimdall.Contracts.Templates;
using Heimdall.Shared.Entities;

/// <summary>
/// Comprehensive catalog of system-provided default blueprints for Machines and Components,
/// specifically modeled for Tier 1 Automotive Electronics &amp; PCBA Manufacturing.
/// </summary>
/// <remarks>
/// The blueprints are data: they live in the embedded resource <c>SystemTemplates.json</c> (groups
/// <c>machine</c>, <c>component</c>, <c>support</c>). Every call returns new entity instances, so callers may
/// attach them to a context.
/// </remarks>
public static class SystemTemplateCatalog
{
    private const string ResourceName = "Heimdall.Infrastructure.Services.SystemTemplates.json";

    private static readonly Lazy<CatalogDocument> Catalog = new(Load);

    public static IReadOnlyList<GenericTemplate> All =>
        GetMachineTemplates().Concat(GetComponentTemplates()).Concat(GetSupportTemplates()).ToList();

    public static IReadOnlyList<GenericTemplate> GetMachineTemplates() => Build(Catalog.Value.Machine);

    public static IReadOnlyList<GenericTemplate> GetComponentTemplates() => Build(Catalog.Value.Component);

    /// <summary>Delegation, telemetry and ticket blueprints.</summary>
    public static IReadOnlyList<GenericTemplate> GetSupportTemplates() => Build(Catalog.Value.Support);

    private static List<GenericTemplate> Build(IReadOnlyList<TemplateDefinition> definitions)
    {
        var now = DateTimeOffset.UtcNow;
        return definitions.Select(d => new GenericTemplate
        {
            Id = d.Id,
            TemplateType = d.Type,
            Code = d.Code,
            Name = d.Name,
            Description = d.Description,
            Category = d.Category,
            Icon = d.Icon,
            Version = "1.0.0",
            Tags = new List<string>(d.Tags),
            SchemaJson = d.SchemaJson,
            DefaultValuesJson = d.DefaultValuesJson,
            IsActive = true,
            IsBuiltin = true,
            OrganizationId = null,
            CreatedAt = now,
            UpdatedAt = now
        }).ToList();
    }

    private static CatalogDocument Load()
    {
        using var stream = typeof(SystemTemplateCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        return new CatalogDocument(Group(root, "machine"), Group(root, "component"), Group(root, "support"));
    }

    private static List<TemplateDefinition> Group(JsonElement root, string name) =>
        root.GetProperty(name).EnumerateArray().Select(t => new TemplateDefinition(
            Guid.Parse(t.GetProperty("id").GetString()!),
            t.GetProperty("type").GetString()!,
            t.GetProperty("code").GetString()!,
            t.GetProperty("name").GetString()!,
            t.GetProperty("description").GetString()!,
            t.GetProperty("category").GetString()!,
            t.GetProperty("icon").GetString()!,
            t.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString()!).ToList(),
            // Round-tripped through the DTO and default options, so the stored JSON is exactly what the
            // seeding wrote before the catalog became a resource.
            JsonSerializer.Serialize(t.GetProperty("schema").Deserialize<List<TemplateFieldDefinitionDto>>()),
            JsonSerializer.Serialize(t.GetProperty("defaultValues").Deserialize<Dictionary<string, object?>>())))
        .ToList();

    private sealed record CatalogDocument(
        IReadOnlyList<TemplateDefinition> Machine,
        IReadOnlyList<TemplateDefinition> Component,
        IReadOnlyList<TemplateDefinition> Support);

    private sealed record TemplateDefinition(
        Guid Id,
        string Type,
        string Code,
        string Name,
        string Description,
        string Category,
        string Icon,
        IReadOnlyList<string> Tags,
        string SchemaJson,
        string DefaultValuesJson);
}
