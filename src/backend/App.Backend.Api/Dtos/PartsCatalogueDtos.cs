namespace App.Backend.Api.Dtos;

using System.Text.Json;
using System.Text.RegularExpressions;
using App.Shared.Entities;

/// <summary>Shared limits and helpers of the parts-inventory catalogue DTOs (<c>api/v1/parts-catalogue</c>).</summary>
public static partial class PartsCatalogueRules
{
    /// <summary>Most entries one import may carry per section.</summary>
    public const int MaxImportCount = 1000;

    /// <summary>Longest list kept per list field.</summary>
    public const int MaxListItems = 100;

    /// <summary>Largest serialized fixed-fields object / instance schema array kept per asset template.</summary>
    public const int MaxJsonLength = 64 * 1024;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]*$")]
    private static partial Regex KeyPattern();

    /// <summary>Null when <paramref name="key"/> is a usable catalogue key of at most <paramref name="max"/> characters.</summary>
    public static string? ValidateKey(string? key, int max) =>
        key == null || (key.Length <= max && KeyPattern().IsMatch(key))
            ? null
            : $"id must be at most {max} characters of letters, digits, '.', '_', ':' or '-'.";

    /// <summary>A generated key: <paramref name="prefix"/> plus 8 random hex digits.</summary>
    public static string NewKey(string prefix) => $"{prefix}-{Guid.NewGuid():N}"[..(prefix.Length + 9)];

    /// <summary>Trimmed, de-duplicated, non-empty list of at most <see cref="MaxListItems"/> entries.</summary>
    public static List<string> Clean(IEnumerable<string>? values) =>
        (values ?? Enumerable.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).Distinct().Take(MaxListItems).ToList();

    public static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// A supplier (<c>api/v1/parts-catalogue/suppliers</c>), field-compatible with the BFF's <c>Supplier</c>:
/// <see cref="Id"/> is the catalogue key (e.g. <c>supp-siemens</c>), unique per organization.
/// </summary>
public sealed class InventorySupplierDto
{
    /// <summary>Catalogue key; generated (<c>supp-xxxxxxxx</c>) when omitted on create.</summary>
    public string? Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Website { get; set; }
    public string? ContactPerson { get; set; }
    public string? Email { get; set; }
    public string? PhoneNumber { get; set; }
    public int? LeadTimeDays { get; set; }
    public string? Address { get; set; }
    public string? Notes { get; set; }
    /// <summary>Owning organization (response only); null = shared.</summary>
    public string? OrganizationId { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public static InventorySupplierDto From(InventorySupplier s) => new()
    {
        Id = s.Key,
        Name = s.Name,
        Website = s.Website,
        ContactPerson = s.ContactPerson,
        Email = s.Email,
        PhoneNumber = s.PhoneNumber,
        LeadTimeDays = s.LeadTimeDays,
        Address = s.Address,
        Notes = s.Notes,
        OrganizationId = s.OrganizationId,
        CreatedAt = s.CreatedAt,
        UpdatedAt = s.UpdatedAt
    };

    /// <summary>Null when valid, otherwise the problem.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) return "Supplier name is required.";
        if (Name.Trim().Length > 255) return "name is too long (255).";
        if (LeadTimeDays is < 0 or > 3650) return "leadTimeDays must be between 0 and 3650.";
        if ((Website?.Length ?? 0) > 500 || (Address?.Length ?? 0) > 500 || (Notes?.Length ?? 0) > 2000
            || (ContactPerson?.Length ?? 0) > 255 || (Email?.Length ?? 0) > 255 || (PhoneNumber?.Length ?? 0) > 64)
            return "A text field is too long.";
        return PartsCatalogueRules.ValidateKey(PartsCatalogueRules.Trimmed(Id), 64);
    }

    /// <summary>Copies the editable fields onto <paramref name="s"/> (not the key or organization).</summary>
    public void ApplyTo(InventorySupplier s)
    {
        s.Name = Name.Trim();
        s.Website = PartsCatalogueRules.Trimmed(Website);
        s.ContactPerson = PartsCatalogueRules.Trimmed(ContactPerson);
        s.Email = PartsCatalogueRules.Trimmed(Email);
        s.PhoneNumber = PartsCatalogueRules.Trimmed(PhoneNumber);
        s.LeadTimeDays = LeadTimeDays ?? 7;
        s.Address = PartsCatalogueRules.Trimmed(Address);
        s.Notes = PartsCatalogueRules.Trimmed(Notes);
    }
}

/// <summary>
/// An asset template (<c>api/v1/parts-catalogue/asset-templates</c>), field-compatible with the BFF's
/// <c>AssetTemplateDefinition</c> without <c>instances</c> (parts still live in the BFF):
/// <see cref="Id"/> is the catalogue key, <see cref="ExtendsTemplateId"/> the parent's key.
/// </summary>
/// <summary>Response of <c>POST parts-catalogue/asset-templates/{id}/next-identifier</c>.</summary>
public sealed class AssetTemplateNextIdentifierDto
{
    /// <summary>The template's pattern with <c>{number}</c> (zero-padded to 4 digits) and <c>{uuid}</c> filled in.</summary>
    public string Identifier { get; set; } = string.Empty;

    /// <summary>The number this call reserved (the template's <c>sequentialCounter</c> after the increment).</summary>
    public int Counter { get; set; }

    /// <summary>Formats an identifier the way the BFF numbered instances: <c>IPC-{number}</c> with 42 is <c>IPC-0042</c>.</summary>
    public static string Format(string pattern, int counter) =>
        (string.IsNullOrWhiteSpace(pattern) ? "AST-{number}" : pattern)
            .Replace("{number}", counter.ToString("D4", System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{uuid}", Guid.NewGuid().ToString(), StringComparison.Ordinal);
}

public sealed class InventoryAssetTemplateDto
{
    /// <summary>Catalogue key; generated (<c>tmpl-&lt;name slug&gt;-xxxx</c>) when omitted on create.</summary>
    public string? Id { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>Hardware (default) or Software.</summary>
    public string? TopLevelCategory { get; set; }
    public string? ExtendsTemplateId { get; set; }
    public string? IdentifierPattern { get; set; }
    public int? SequentialCounter { get; set; }
    public string? Description { get; set; }
    public string? Icon { get; set; }
    /// <summary>JSON object: manufacturer, supplier, category, basePriceEur, specs, defaultOwner.</summary>
    public JsonElement? FixedFields { get; set; }
    /// <summary>JSON array of field definitions (key, label, type, unit, options, defaultValue, required, description).</summary>
    public JsonElement? InstanceSpecificFieldsSchema { get; set; }
    public List<string>? Tags { get; set; }
    /// <summary>Owning organization (response only); null = shared.</summary>
    public string? OrganizationId { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    public static readonly string[] TopLevelCategories = { "Hardware", "Software" };

    /// <summary>Instance fields of a template created without a schema (the BFF's former default).</summary>
    public const string DefaultInstanceSchemaJson =
        """[{"key":"serialNumber","label":"Serial Number","type":"string","required":true},{"key":"location","label":"Warehouse / Location","type":"string","required":true}]""";

    public static InventoryAssetTemplateDto From(InventoryAssetTemplate t) => new()
    {
        Id = t.Key,
        Name = t.Name,
        TopLevelCategory = t.TopLevelCategory,
        ExtendsTemplateId = t.ExtendsTemplateKey,
        IdentifierPattern = t.IdentifierPattern,
        SequentialCounter = t.SequentialCounter,
        Description = t.Description,
        Icon = t.Icon,
        FixedFields = Parse(t.FixedFieldsJson, "{}"),
        InstanceSpecificFieldsSchema = Parse(t.InstanceFieldsSchemaJson, "[]"),
        Tags = t.Tags,
        OrganizationId = t.OrganizationId,
        CreatedAt = t.CreatedAt,
        UpdatedAt = t.UpdatedAt
    };

    private static JsonElement Parse(string json, string fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var doc = JsonDocument.Parse(fallback);
            return doc.RootElement.Clone();
        }
    }

    private string Category => TopLevelCategories.FirstOrDefault(c => string.Equals(c, TopLevelCategory?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? "Hardware";

    /// <summary>Null when valid, otherwise the problem. A <paramref name="partial"/> update may omit the name.</summary>
    public string? Validate(bool partial = false)
    {
        if (string.IsNullOrWhiteSpace(Name) && !partial) return "Template name is required.";
        if ((Name?.Trim().Length ?? 0) > 255) return "name is too long (255).";
        if (TopLevelCategory != null && !TopLevelCategories.Any(c => string.Equals(c, TopLevelCategory.Trim(), StringComparison.OrdinalIgnoreCase)))
            return "topLevelCategory must be Hardware or Software.";
        if (FixedFields is { } fixedFields && fixedFields.ValueKind is not (JsonValueKind.Object or JsonValueKind.Null))
            return "fixedFields must be a JSON object.";
        if (InstanceSpecificFieldsSchema is { } schema && schema.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            return "instanceSpecificFieldsSchema must be a JSON array.";
        if ((FixedFields?.GetRawText().Length ?? 0) > PartsCatalogueRules.MaxJsonLength
            || (InstanceSpecificFieldsSchema?.GetRawText().Length ?? 0) > PartsCatalogueRules.MaxJsonLength)
            return $"fixedFields and instanceSpecificFieldsSchema are limited to {PartsCatalogueRules.MaxJsonLength} characters each.";
        if ((IdentifierPattern?.Length ?? 0) > 128 || (Description?.Length ?? 0) > 2000 || (Icon?.Length ?? 0) > 64) return "A text field is too long.";
        if (SequentialCounter is < 0) return "sequentialCounter must not be negative.";
        return PartsCatalogueRules.ValidateKey(PartsCatalogueRules.Trimmed(Id), 128)
               ?? PartsCatalogueRules.ValidateKey(PartsCatalogueRules.Trimmed(ExtendsTemplateId), 128);
    }

    /// <summary>
    /// Copies the fields onto <paramref name="t"/> (not the key or organization). With <paramref name="partial"/>
    /// (update), omitted (null) fields keep their value and <see cref="FixedFields"/> is merged key by key.
    /// </summary>
    public void ApplyTo(InventoryAssetTemplate t, bool partial)
    {
        if (!string.IsNullOrWhiteSpace(Name)) t.Name = Name.Trim();
        if (!partial || TopLevelCategory != null) t.TopLevelCategory = Category;
        if (!partial || ExtendsTemplateId != null) t.ExtendsTemplateKey = PartsCatalogueRules.Trimmed(ExtendsTemplateId);
        if (!partial || IdentifierPattern != null) t.IdentifierPattern = PartsCatalogueRules.Trimmed(IdentifierPattern) ?? "AST-{number}";
        if (!partial || SequentialCounter != null) t.SequentialCounter = SequentialCounter ?? 100;
        if (!partial || Description != null) t.Description = Description?.Trim() ?? string.Empty;
        if (!partial || Icon != null) t.Icon = PartsCatalogueRules.Trimmed(Icon) ?? (t.TopLevelCategory == "Software" ? "Code" : "Cpu");
        if (FixedFields is { ValueKind: JsonValueKind.Object } fixedFields)
            t.FixedFieldsJson = partial ? Merge(t.FixedFieldsJson, fixedFields) : fixedFields.GetRawText();
        else if (!partial)
            t.FixedFieldsJson = JsonSerializer.Serialize(new { manufacturer = "", category = t.TopLevelCategory, basePriceEur = 0, specs = new { } });
        if (InstanceSpecificFieldsSchema is { ValueKind: JsonValueKind.Array } schema) t.InstanceFieldsSchemaJson = schema.GetRawText();
        else if (!partial) t.InstanceFieldsSchemaJson = DefaultInstanceSchemaJson;
        if (!partial || Tags != null) t.Tags = PartsCatalogueRules.Clean(Tags);
    }

    /// <summary>Top-level keys of <paramref name="updates"/> replace those of <paramref name="existingJson"/>.</summary>
    private static string Merge(string existingJson, JsonElement updates)
    {
        var merged = new Dictionary<string, JsonElement>();
        try
        {
            using var existing = JsonDocument.Parse(existingJson);
            if (existing.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var property in existing.RootElement.EnumerateObject()) merged[property.Name] = property.Value.Clone();
        }
        catch (JsonException)
        {
            // An unreadable stored value is replaced by the update.
        }
        foreach (var property in updates.EnumerateObject()) merged[property.Name] = property.Value.Clone();
        return JsonSerializer.Serialize(merged);
    }
}

/// <summary>
/// A machine spare-part policy (<c>api/v1/parts-catalogue/spare-part-policies</c>), field-compatible with the BFF's
/// <c>MachineSparePartItem</c>: <see cref="Id"/> is the catalogue key. The response adds
/// <see cref="EffectiveMinQuantity"/> and <see cref="RequiredSparesCalculated"/> (from the policy alone) and, when
/// <see cref="PartId"/> is a backend inventory item id, the stock fields (<see cref="OnHandSpares"/>,
/// <see cref="AlternativeSparesAvailable"/>, <see cref="CoverageStatus"/>, <see cref="TotalHoldingValuationEur"/>).
/// </summary>
public sealed class SparePartPolicyDto
{
    /// <summary>Catalogue key; generated (<c>sp-xxxxxxxx</c>) when omitted on create.</summary>
    public string? Id { get; set; }
    public string MachineId { get; set; } = string.Empty;
    public string? MachineName { get; set; }
    public string PartId { get; set; } = string.Empty;
    public string? PartName { get; set; }
    public string? CustomIdentifier { get; set; }
    public int? UnitsPerMachine { get; set; }
    public double FractionalRatio { get; set; }
    public double? MinQuantity { get; set; }
    public double? MinQuantityScalar { get; set; }
    public int? UpperBoundQuantity { get; set; }
    public decimal? UpperBoundCostEur { get; set; }
    public int ActiveMachinesInProduction { get; set; }
    public decimal UnitPriceEur { get; set; }
    public List<string>? AlternatePartIds { get; set; }
    /// <summary>Response only: round(minQuantity × (minQuantityScalar ?? 1), 2), null without a minimum.</summary>
    public double? EffectiveMinQuantity { get; set; }
    /// <summary>
    /// Response only: ceil(activeMachinesInProduction × fractionalRatio), at least ceil(effectiveMinQuantity), capped by
    /// upperBoundQuantity and by floor(upperBoundCostEur / unitPriceEur) when positive, and at least 1.
    /// </summary>
    public int? RequiredSparesCalculated { get; set; }
    /// <summary>
    /// Response only: spares on the shelf, i.e. the part's backend inventory item in storage (<c>InStorage</c>; its
    /// <c>stockQuantity</c> for a stock item, else 1). Null when the part is not a backend inventory item.
    /// </summary>
    public int? OnHandSpares { get; set; }
    /// <summary>Response only: the same count over <see cref="AlternatePartIds"/> that are backend inventory items.</summary>
    public int? AlternativeSparesAvailable { get; set; }
    /// <summary>
    /// Response only: <c>surplus</c> (on hand &gt; 1.5 × required), <c>covered</c> (on hand, or with alternatives,
    /// reaches the requirement), <c>critical</c> (nothing at all), else <c>shortage</c>. Null with <see cref="OnHandSpares"/>.
    /// </summary>
    public string? CoverageStatus { get; set; }
    /// <summary>Response only: on hand × unit price.</summary>
    public decimal? TotalHoldingValuationEur { get; set; }
    /// <summary>Owning organization (response only); null = shared.</summary>
    public string? OrganizationId { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>
    /// Adds the stock fields from <paramref name="sparesOf"/> (spares on the shelf of an inventory item id, null when
    /// unknown); left empty when the policy's part is unknown.
    /// </summary>
    public SparePartPolicyDto WithCoverage(Func<string, int?> sparesOf)
    {
        if (sparesOf(PartId) is not { } onHand) return this;
        var alternatives = (AlternatePartIds ?? new List<string>()).Sum(id => sparesOf(id) ?? 0);
        var required = RequiredSparesCalculated ?? 1;
        OnHandSpares = onHand;
        AlternativeSparesAvailable = alternatives;
        CoverageStatus = onHand >= required ? (onHand > required * 1.5 ? "surplus" : "covered")
            : onHand + alternatives >= required ? "covered"
            : onHand + alternatives == 0 ? "critical"
            : "shortage";
        TotalHoldingValuationEur = onHand * UnitPriceEur;
        return this;
    }

    public static SparePartPolicyDto From(SparePartPolicy p)
    {
        var (effectiveMin, required) = Calculate(p);
        return new SparePartPolicyDto
        {
            Id = p.Key,
            MachineId = p.MachineId,
            MachineName = p.MachineName,
            PartId = p.PartId,
            PartName = p.PartName,
            CustomIdentifier = p.CustomIdentifier,
            UnitsPerMachine = p.UnitsPerMachine,
            FractionalRatio = p.FractionalRatio,
            MinQuantity = p.MinQuantity,
            MinQuantityScalar = p.MinQuantityScalar,
            UpperBoundQuantity = p.UpperBoundQuantity,
            UpperBoundCostEur = p.UpperBoundCostEur,
            ActiveMachinesInProduction = p.ActiveMachinesInProduction,
            UnitPriceEur = p.UnitPriceEur,
            AlternatePartIds = p.AlternatePartIds,
            EffectiveMinQuantity = effectiveMin,
            RequiredSparesCalculated = required,
            OrganizationId = p.OrganizationId,
            UpdatedAt = p.UpdatedAt
        };
    }

    /// <summary>The BFF's former spare-requirement formula (see <see cref="RequiredSparesCalculated"/>).</summary>
    public static (double? EffectiveMin, int Required) Calculate(SparePartPolicy p)
    {
        var needed = (int)Math.Ceiling(p.ActiveMachinesInProduction * p.FractionalRatio);
        double? effectiveMin = null;
        if (p.MinQuantity is { } min)
        {
            effectiveMin = Math.Round(min * (p.MinQuantityScalar ?? 1.0), 2, MidpointRounding.AwayFromZero);
            needed = Math.Max(needed, (int)Math.Ceiling(effectiveMin.Value));
        }
        if (p.UpperBoundQuantity is > 0) needed = Math.Min(needed, p.UpperBoundQuantity.Value);
        if (p.UpperBoundCostEur is > 0 && p.UnitPriceEur > 0)
        {
            var maxAffordable = (int)Math.Min(int.MaxValue, Math.Floor(p.UpperBoundCostEur.Value / p.UnitPriceEur));
            if (maxAffordable > 0) needed = Math.Min(needed, maxAffordable);
        }
        return (effectiveMin, Math.Max(1, needed));
    }

    /// <summary>Null when valid, otherwise the problem.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(MachineId) || string.IsNullOrWhiteSpace(PartId)) return "machineId and partId are required.";
        if (MachineId.Trim().Length > 128 || PartId.Trim().Length > 128 || (MachineName?.Length ?? 0) > 255
            || (PartName?.Length ?? 0) > 255 || (CustomIdentifier?.Length ?? 0) > 128)
            return "A text field is too long.";
        if (!double.IsFinite(FractionalRatio) || FractionalRatio is < 0 or > 1000) return "fractionalRatio must be between 0 and 1000.";
        if (MinQuantity is { } min && (!double.IsFinite(min) || min < 0)) return "minQuantity must not be negative.";
        if (MinQuantityScalar is { } scalar && (!double.IsFinite(scalar) || scalar < 0 || scalar > 100)) return "minQuantityScalar must be between 0 and 100.";
        if (UpperBoundQuantity is < 0 || UpperBoundCostEur is < 0 || UnitPriceEur < 0 || ActiveMachinesInProduction < 0 || UnitsPerMachine is < 0)
            return "Quantities and prices must not be negative.";
        return PartsCatalogueRules.ValidateKey(PartsCatalogueRules.Trimmed(Id), 64);
    }

    /// <summary>Copies the policy fields onto <paramref name="p"/> (not the key or organization).</summary>
    public void ApplyTo(SparePartPolicy p)
    {
        p.MachineId = MachineId.Trim();
        p.MachineName = MachineName?.Trim() ?? p.MachineId;
        p.PartId = PartId.Trim();
        p.PartName = PartName?.Trim() ?? p.PartId;
        p.CustomIdentifier = PartsCatalogueRules.Trimmed(CustomIdentifier);
        p.UnitsPerMachine = UnitsPerMachine ?? 1;
        p.FractionalRatio = FractionalRatio;
        p.MinQuantity = MinQuantity;
        p.MinQuantityScalar = MinQuantityScalar;
        p.UpperBoundQuantity = UpperBoundQuantity;
        p.UpperBoundCostEur = UpperBoundCostEur;
        p.ActiveMachinesInProduction = ActiveMachinesInProduction;
        p.UnitPriceEur = UnitPriceEur;
        p.AlternatePartIds = PartsCatalogueRules.Clean(AlternatePartIds);
    }
}

/// <summary>
/// Body of <c>POST api/v1/parts-catalogue/import</c>: the BFF's former seed catalogue (suppliers, plus
/// <c>templates</c> and <c>sparePartsPolicies</c> of <c>fixtures/canonical_inventory_dataset.json</c>), upserted by id.
/// </summary>
public sealed class PartsCatalogueImportDto
{
    public List<InventorySupplierDto>? Suppliers { get; set; }
    /// <summary>Asset templates; the dataset's <c>templates</c> array.</summary>
    public List<InventoryAssetTemplateDto>? Templates { get; set; }
    /// <summary>Spare-part policies; the dataset's <c>sparePartsPolicies</c> array (computed fields are ignored).</summary>
    public List<SparePartPolicyDto>? SparePartsPolicies { get; set; }
}

/// <summary>Created / updated counts of one catalogue section.</summary>
public sealed record PartsCatalogueImportCountsDto(int Created, int Updated);

/// <summary>Result of a catalogue import; <see cref="Rejected"/> lists invalid entries ("section id: problem").</summary>
public sealed record PartsCatalogueImportResultDto(
    PartsCatalogueImportCountsDto Suppliers,
    PartsCatalogueImportCountsDto Templates,
    PartsCatalogueImportCountsDto SparePartsPolicies,
    IReadOnlyList<string> Rejected);
