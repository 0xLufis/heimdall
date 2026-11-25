namespace Heimdall.Backend.Api.Services.Inventory;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Enums;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Machine import into the backend inventory (replaces the BFF's in-memory machine document import).
/// <list type="bullet">
/// <item>Machines are matched by <c>ExternalId</c> within the organisation, or by <c>MachineId</c> when the
/// request names an existing machine (one created in Heimdall has no external id: it adopts the import's;
/// a different external id on it, or the import's on another machine, is a conflict). Parts are matched by
/// <c>ExternalId</c> within their machine. A match is updated (descriptive fields only), anything else is
/// created; items missing from an import are left alone.</item>
/// <item>Parts are <see cref="HardwareComponent"/> or <see cref="SoftwareAsset"/> items installed in the
/// machine (<c>EquipmentStatus</c> InMachine, condition New on create); children point to their parent
/// part. Each top-level part also gets a component slot (<see cref="MachineComponent"/>, slot id = the
/// part's external id) holding it as the current part.</item>
/// <item>One <c>SaveChanges</c>: the import is applied completely or not at all. A dry run computes the
/// same result without writing.</item>
/// </list>
/// The request-scoped <see cref="AppDbContext"/> is tenant-filtered; every lookup also names the
/// organisation explicitly, so a platform administrator (unfiltered context) imports into exactly one.
/// </summary>
public sealed class MachineImportService : IMachineImportService
{
    public const int MaxMachines = 200;
    public const int MaxPartsPerMachine = 2000;
    public const string ActionCreate = "Create";
    public const string ActionUpdate = "Update";
    public const string ActionUnchanged = "Unchanged";
    public const string MatchedByMachineId = "MachineId";
    public const string MatchedByExternalId = "ExternalId";

    private readonly AppDbContext _db;

    public MachineImportService(AppDbContext db) => _db = db;

    public IReadOnlyList<string> Validate(MachineImportRequestDto request)
    {
        var problems = new List<string>();
        if (request?.Machines == null || request.Machines.Count == 0)
        {
            problems.Add("machines: at least one machine is required");
            return problems;
        }
        if (request.Machines.Count > MaxMachines) problems.Add($"machines: {request.Machines.Count} exceed the limit of {MaxMachines} per request");
        if (request.Source is { Length: > 64 }) problems.Add("source: longer than 64 characters");

        var machineIds = new HashSet<string>(StringComparer.Ordinal);
        var targetIds = new HashSet<Guid>();
        for (int i = 0; i < request.Machines.Count; i++)
        {
            var machine = request.Machines[i];
            string at = $"machines[{i}]";
            if (machine == null) { problems.Add($"{at}: is null"); continue; }
            CheckText(problems, $"{at}.externalId", machine.ExternalId, 200, required: true);
            CheckText(problems, $"{at}.name", machine.Name, 200, required: machine.MachineId == null);
            if (machine.MachineId is { } targetId && (targetId == Guid.Empty || !targetIds.Add(targetId)))
            {
                problems.Add(targetId == Guid.Empty ? $"{at}.machineId: is empty" : $"{at}.machineId: '{targetId}' appears more than once");
            }
            CheckText(problems, $"{at}.customIdentifier", machine.CustomIdentifier, 200, required: false);
            CheckText(problems, $"{at}.machineType", machine.MachineType, 200, required: false);
            CheckText(problems, $"{at}.serialNumber", machine.SerialNumber, 200, required: false);
            CheckText(problems, $"{at}.plantId", machine.PlantId, 200, required: false);
            if (!string.IsNullOrWhiteSpace(machine.ExternalId) && !machineIds.Add(machine.ExternalId.Trim()))
            {
                problems.Add($"{at}.externalId: '{machine.ExternalId}' appears more than once");
            }

            var parts = machine.Parts ?? new List<MachineImportPartDto>();
            int total = parts.Count + parts.Sum(p => p?.Children?.Count ?? 0);
            if (total > MaxPartsPerMachine) problems.Add($"{at}.parts: {total} exceed the limit of {MaxPartsPerMachine} per machine");

            var partIds = new HashSet<string>(StringComparer.Ordinal);
            for (int j = 0; j < parts.Count; j++)
            {
                CheckPart(problems, $"{at}.parts[{j}]", parts[j], partIds, allowChildren: true);
            }
        }
        return problems;
    }

    private static void CheckPart(List<string> problems, string at, MachineImportPartDto? part, HashSet<string> partIds, bool allowChildren)
    {
        if (part == null) { problems.Add($"{at}: is null"); return; }
        CheckText(problems, $"{at}.externalId", part.ExternalId, 200, required: true);
        CheckText(problems, $"{at}.name", part.Name, 200, required: true);
        foreach (var (field, value) in new[] { ("manufacturer", part.Manufacturer), ("modelNumber", part.ModelNumber), ("serialNumber", part.SerialNumber), ("version", part.Version), ("location", part.Location) })
        {
            CheckText(problems, $"{at}.{field}", value, 200, required: false);
        }
        if (ParseCategory(part.Category) == null) problems.Add($"{at}.category: '{part.Category}' is not Hardware or Software");
        if (part.Quantity is < 1 or > 1_000_000) problems.Add($"{at}.quantity: {part.Quantity} is outside 1..1000000");
        if (!string.IsNullOrWhiteSpace(part.ExternalId) && !partIds.Add(part.ExternalId.Trim()))
        {
            problems.Add($"{at}.externalId: '{part.ExternalId}' appears more than once in this machine");
        }

        var children = part.Children ?? new List<MachineImportPartDto>();
        if (children.Count > 0 && !allowChildren)
        {
            problems.Add($"{at}.children: sub-components cannot have children");
            return;
        }
        for (int k = 0; k < children.Count; k++)
        {
            CheckPart(problems, $"{at}.children[{k}]", children[k], partIds, allowChildren: false);
        }
    }

    private static void CheckText(List<string> problems, string field, string? value, int max, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required) problems.Add($"{field}: is required");
            return;
        }
        if (value.Length > max) problems.Add($"{field}: longer than {max} characters");
        if (value.Any(char.IsControl)) problems.Add($"{field}: contains control characters");
    }

    private static string? ParseCategory(string? category) => (category ?? "Hardware").Trim() switch
    {
        var c when c.Equals("Hardware", StringComparison.OrdinalIgnoreCase) => "Hardware",
        var c when c.Equals("Software", StringComparison.OrdinalIgnoreCase) => "Software",
        _ => null
    };

    public async Task<MachineImportResultDto> ImportAsync(MachineImportRequestDto request, string organizationId, CancellationToken cancellationToken)
    {
        var problems = Validate(request);
        if (problems.Count > 0) throw new ArgumentException(string.Join("; ", problems));

        string source = string.IsNullOrWhiteSpace(request.Source) ? "api" : request.Source.Trim();
        var externalIds = request.Machines.Select(m => m.ExternalId.Trim()).ToList();
        var existingMachines = await _db.InventoryItems.OfType<Machine>()
            .Where(m => m.OrganizationId == organizationId && m.ExternalId != null && externalIds.Contains(m.ExternalId))
            .ToListAsync(cancellationToken);
        var machinesByExternalId = existingMachines
            .GroupBy(m => m.ExternalId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(m => m.CreatedAt).First(), StringComparer.Ordinal);
        var targetIds = request.Machines.Where(m => m.MachineId != null).Select(m => m.MachineId!.Value).ToList();
        var targets = targetIds.Count == 0
            ? new Dictionary<Guid, Machine>()
            : await _db.InventoryItems.OfType<Machine>()
                .Where(m => m.OrganizationId == organizationId && targetIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, cancellationToken);

        var manufacturerNames = request.Machines.SelectMany(m => Flatten(m.Parts)).Select(p => p.Part.Manufacturer?.Trim())
            .Where(n => !string.IsNullOrEmpty(n)).Select(n => n!.ToLowerInvariant()).Distinct().ToList();
        var manufacturers = manufacturerNames.Count == 0
            ? new Dictionary<string, Guid>()
            : (await _db.Manufacturers.Where(m => manufacturerNames.Contains(m.Name.ToLower())).ToListAsync(cancellationToken))
                .GroupBy(m => m.Name.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First().Id);

        var result = new MachineImportResultDto { DryRun = request.DryRun };
        var now = DateTimeOffset.UtcNow;
        foreach (var item in request.Machines)
        {
            string externalId = item.ExternalId.Trim();
            var machineResult = new MachineImportMachineResultDto { ExternalId = externalId, Name = item.Name?.Trim() ?? string.Empty };
            Machine? machine;
            if (item.MachineId is { } targetId)
            {
                machine = Target(targets, targetId, externalId, machinesByExternalId);
                machineResult.MatchedBy = MatchedByMachineId;
                machineResult.ExternalIdAdopted = machine.ExternalId == null;
            }
            else
            {
                machinesByExternalId.TryGetValue(externalId, out machine);
                if (machine != null) machineResult.MatchedBy = MatchedByExternalId;
            }

            if (machine == null)
            {
                machineResult.Action = ActionCreate;
                result.MachinesCreated++;
                if (!request.DryRun)
                {
                    machine = new Machine
                    {
                        Id = Guid.NewGuid(),
                        OrganizationId = organizationId,
                        ExternalId = externalId,
                        Status = "active",
                        CreatedAt = now,
                        Metadata = SourceMetadata(source, null)
                    };
                    ApplyMachine(machine, item);
                    machine.UpdatedAt = now;
                    _db.InventoryItems.Add(machine);
                    machineResult.MachineId = machine.Id;
                }
            }
            else
            {
                bool changed = ApplyMachine(machine, item, dryRun: request.DryRun) | machineResult.ExternalIdAdopted;
                if (machineResult.ExternalIdAdopted && !request.DryRun) machine.ExternalId = externalId;
                machineResult.MachineId = machine.Id;
                if (string.IsNullOrWhiteSpace(item.Name)) machineResult.Name = machine.Name;
                machineResult.Action = changed ? ActionUpdate : ActionUnchanged;
                if (changed) { result.MachinesUpdated++; if (!request.DryRun) machine.UpdatedAt = now; }
                else result.MachinesUnchanged++;
            }

            await ImportPartsAsync(machine, item, source, manufacturers, request.DryRun, now, machineResult, result, cancellationToken);
            result.Machines.Add(machineResult);
        }

        if (!request.DryRun) await _db.SaveChangesAsync(cancellationToken);
        return result;
    }

    /// <summary>
    /// The machine named by <c>machineId</c>; it must be in the organisation and either carry
    /// <paramref name="externalId"/> already or none while no other machine carries it.
    /// </summary>
    private static Machine Target(Dictionary<Guid, Machine> targets, Guid machineId, string externalId, Dictionary<string, Machine> machinesByExternalId)
    {
        if (!targets.TryGetValue(machineId, out var machine))
        {
            throw new MachineImportTargetException(MachineImportTargetProblem.NotFound, $"Machine {machineId} was not found in this organisation.");
        }
        if (machine.ExternalId != null && !string.Equals(machine.ExternalId, externalId, StringComparison.Ordinal))
        {
            throw new MachineImportTargetException(MachineImportTargetProblem.ExternalIdConflict,
                $"Machine {machineId} already has the external id '{machine.ExternalId}', not '{externalId}'.");
        }
        if (machinesByExternalId.TryGetValue(externalId, out var other) && other.Id != machine.Id)
        {
            throw new MachineImportTargetException(MachineImportTargetProblem.ExternalIdConflict,
                $"The external id '{externalId}' already belongs to machine {other.Id} ({other.Name}).");
        }
        return machine;
    }

    private async Task ImportPartsAsync(Machine? machine, MachineImportMachineDto item, string source, Dictionary<string, Guid> manufacturers,
        bool dryRun, DateTimeOffset now, MachineImportMachineResultDto machineResult, MachineImportResultDto result, CancellationToken cancellationToken)
    {
        var existingParts = new Dictionary<string, BaseInventoryItem>(StringComparer.Ordinal);
        var existingSlots = new Dictionary<string, MachineComponent>(StringComparer.Ordinal);
        if (machine != null && _db.Entry(machine).State != EntityState.Added)
        {
            var machineId = machine.Id;
            foreach (var part in await _db.InventoryItems
                         .Where(p => p.OrganizationId == machine.OrganizationId && p.MachineId == machineId && p.ExternalId != null)
                         .ToListAsync(cancellationToken))
            {
                existingParts.TryAdd(part.ExternalId!, part);
            }
            foreach (var slot in await _db.MachineComponents.Where(c => c.MachineId == machineId).ToListAsync(cancellationToken))
            {
                existingSlots.TryAdd(slot.FunctionalSlotIdentifier, slot);
            }
        }

        var created = new Dictionary<string, BaseInventoryItem>(StringComparer.Ordinal);
        foreach (var (part, parent) in Flatten(item.Parts))
        {
            string externalId = part.ExternalId.Trim();
            string category = ParseCategory(part.Category)!;
            var partResult = new MachineImportPartResultDto
            {
                ExternalId = externalId,
                ParentExternalId = parent?.ExternalId.Trim(),
                Name = part.Name.Trim(),
                Category = category
            };

            existingParts.TryGetValue(externalId, out var entity);
            if (entity != null && (category == "Software") != entity is SoftwareAsset)
            {
                throw new ArgumentException($"machine {item.ExternalId}, part {externalId}: exists as {(entity is SoftwareAsset ? "Software" : "Hardware")} and cannot become {category}");
            }

            Guid? parentId = null;
            if (parent != null)
            {
                string parentExternalId = parent.ExternalId.Trim();
                parentId = created.TryGetValue(parentExternalId, out var p) ? p.Id : existingParts.TryGetValue(parentExternalId, out var e) ? e.Id : null;
            }
            Guid? manufacturerId = part.Manufacturer is { } name && manufacturers.TryGetValue(name.Trim().ToLowerInvariant(), out var id) ? id : null;

            if (entity == null)
            {
                partResult.Action = ActionCreate;
                result.PartsCreated++;
                if (!dryRun && machine != null)
                {
                    entity = category == "Software" ? new SoftwareAsset() : new HardwareComponent();
                    entity.Id = Guid.NewGuid();
                    entity.OrganizationId = machine.OrganizationId;
                    entity.ExternalId = externalId;
                    entity.MachineId = machine.Id;
                    entity.EquipmentStatus = InventoryEquipmentStatuses.InMachine;
                    entity.Condition = InventoryConditions.New;
                    entity.CreatedAt = now;
                    ApplyPart(entity, part, parentId, manufacturerId, source);
                    entity.UpdatedAt = now;
                    _db.InventoryItems.Add(entity);
                    partResult.PartId = entity.Id;
                }
            }
            else
            {
                bool changed = ApplyPart(entity, part, parentId, manufacturerId, source, dryRun);
                partResult.PartId = entity.Id;
                partResult.Action = changed ? ActionUpdate : ActionUnchanged;
                if (changed) { result.PartsUpdated++; if (!dryRun) entity.UpdatedAt = now; }
                else result.PartsUnchanged++;
            }

            if (entity != null) created[externalId] = entity;
            if (parent == null && !dryRun && machine != null && entity != null)
            {
                UpsertSlot(machine, entity, part, category, existingSlots, now);
            }
            machineResult.Parts.Add(partResult);
        }
    }

    private void UpsertSlot(Machine machine, BaseInventoryItem part, MachineImportPartDto dto, string category, Dictionary<string, MachineComponent> slots, DateTimeOffset now)
    {
        string slotId = dto.ExternalId.Trim();
        if (!slots.TryGetValue(slotId, out var slot))
        {
            slot = new MachineComponent
            {
                Id = Guid.NewGuid(),
                MachineId = machine.Id,
                FunctionalSlotIdentifier = slotId,
                InstalledAt = now
            };
            _db.MachineComponents.Add(slot);
            slots[slotId] = slot;
        }
        slot.Name = dto.Name.Trim();
        slot.Category = category == "Software" ? ComponentCategory.SoftwareBinary : ComponentCategory.Hardware;
        if (slot.CurrentPartId != part.Id)
        {
            slot.CurrentPartId = part.Id;
            slot.UpdatedAt = now;
        }
        if (!slot.Tags.Contains("Imported")) slot.Tags.Add("Imported");
    }

    /// <summary>Copies descriptive fields; returns whether anything differs. With <paramref name="dryRun"/> nothing is changed.</summary>
    private static bool ApplyMachine(Machine machine, MachineImportMachineDto dto, bool dryRun = false)
    {
        var name = string.IsNullOrWhiteSpace(dto.Name) ? machine.Name : dto.Name.Trim();
        var customIdentifier = string.IsNullOrWhiteSpace(dto.CustomIdentifier)
            ? (string.IsNullOrEmpty(machine.CustomIdentifier) ? dto.ExternalId.Trim() : machine.CustomIdentifier)
            : dto.CustomIdentifier.Trim();
        var machineType = Keep(dto.MachineType, machine.MachineType);
        var serial = Keep(dto.SerialNumber, machine.SerialNumber);
        var plant = Keep(dto.PlantId, machine.PlantId);

        bool changed = machine.Name != name || machine.CustomIdentifier != customIdentifier || machine.MachineType != machineType
            || machine.SerialNumber != serial || machine.PlantId != plant;
        if (changed && !dryRun)
        {
            machine.Name = name;
            machine.CustomIdentifier = customIdentifier;
            machine.MachineType = machineType;
            machine.SerialNumber = serial;
            machine.PlantId = plant;
        }
        return changed;
    }

    private static bool ApplyPart(BaseInventoryItem entity, MachineImportPartDto dto, Guid? parentId, Guid? manufacturerId, string source, bool dryRun = false)
    {
        var name = dto.Name.Trim();
        var serial = Keep(dto.SerialNumber, entity.SerialNumber);
        var location = Keep(dto.Location, entity.StorageLocation);
        var manufacturer = manufacturerId ?? entity.ManufacturerId;
        bool isStock = dto.Quantity > 1;
        int? quantity = isStock ? dto.Quantity : null;
        string? model = entity is HardwareComponent hw ? Keep(dto.ModelNumber, hw.ModelNumber) : null;
        string? version = entity is SoftwareAsset sw ? Keep(dto.Version, sw.Version) : null;
        string? manufacturerName = manufacturerId == null && !string.IsNullOrWhiteSpace(dto.Manufacturer) ? dto.Manufacturer.Trim() : null;
        string? currentManufacturerName = entity.Metadata?.RootElement.TryGetProperty("manufacturerName", out var m) == true ? m.GetString() : null;

        bool changed = entity.Name != name || entity.SerialNumber != serial || entity.StorageLocation != location
            || entity.ManufacturerId != manufacturer || entity.ParentId != parentId || entity.IsStockItem != isStock
            || entity.StockQuantity != quantity
            || (entity is HardwareComponent h && h.ModelNumber != model)
            || (entity is SoftwareAsset s && s.Version != version)
            || (manufacturerName != null && manufacturerName != currentManufacturerName);
        if (dryRun) return changed;

        entity.Name = name;
        entity.SerialNumber = serial;
        entity.StorageLocation = location;
        entity.ManufacturerId = manufacturer;
        entity.ParentId = parentId;
        entity.IsStockItem = isStock;
        entity.StockQuantity = quantity;
        if (entity is HardwareComponent hardware) hardware.ModelNumber = model;
        if (entity is SoftwareAsset software) software.Version = version;
        if (entity.Metadata == null || manufacturerName != currentManufacturerName)
        {
            entity.Metadata = SourceMetadata(source, manufacturerName ?? currentManufacturerName);
        }
        return changed;
    }

    private static string? Keep(string? incoming, string? current) => string.IsNullOrWhiteSpace(incoming) ? current : incoming.Trim();

    private static JsonDocument SourceMetadata(string source, string? manufacturerName)
    {
        var node = new Dictionary<string, string> { ["importSource"] = source };
        if (manufacturerName != null) node["manufacturerName"] = manufacturerName;
        return JsonSerializer.SerializeToDocument(node);
    }

    /// <summary>Parts in import order, each child right after its parent.</summary>
    private static IEnumerable<(MachineImportPartDto Part, MachineImportPartDto? Parent)> Flatten(List<MachineImportPartDto>? parts)
    {
        foreach (var part in parts ?? new List<MachineImportPartDto>())
        {
            yield return (part, null);
            foreach (var child in part.Children ?? new List<MachineImportPartDto>()) yield return (child, part);
        }
    }
}
