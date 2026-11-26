namespace Heimdall.Infrastructure.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Machine;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;

public class ComponentInventoryBridge : IComponentInventoryBridge
{
    private readonly AppDbContext _context;
    private readonly IInventoryStockService _stock;

    public ComponentInventoryBridge(AppDbContext context, IInventoryStockService? stock = null)
    {
        _context = context;
        _stock = stock ?? new InventoryStockService(context);
    }

    public async Task<ComponentPartAssignmentResult> AssignPartAsync(AssignPartToComponentRequestDto request, CancellationToken cancellationToken = default)
    {
        var machine = await _context.Machines.FirstOrDefaultAsync(m => m.Id == request.MachineId, cancellationToken);
        if (machine == null)
        {
            return new ComponentPartAssignmentResult
            {
                Success = false,
                Message = $"Target Machine with ID {request.MachineId} not found."
            };
        }
        // Slots, part history and the service log are the station's: a shared station is read-only for tenants (403).
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);

        var part = await _context.InventoryItems.FirstOrDefaultAsync(i => i.Id == request.PartId, cancellationToken);
        if (part == null)
        {
            return new ComponentPartAssignmentResult
            {
                Success = false,
                Message = $"Inventory Part with ID {request.PartId} not found."
            };
        }
        // Only a spare part goes into a slot: not a station, and not a client PC's agent-reported hardware.
        if (part is Machine or PcHardware)
        {
            return new ComponentPartAssignmentResult
            {
                Success = false,
                Message = $"Inventory item {request.PartId} is not a spare part (a {part.GetType().Name} cannot be assigned to a slot)."
            };
        }
        // The part's stock is consumed and its location changed: a shared (organisation-less) part is read-only for tenants,
        // and a part goes only into a station of its own organisation.
        TenantWriteScope.EnsureMayChange(_context, part.OrganizationId);
        if (_context.CurrentOrganizationId != null && part.OrganizationId != machine.OrganizationId)
        {
            return new ComponentPartAssignmentResult
            {
                Success = false,
                Message = "The part belongs to another organisation than the station."
            };
        }

        // Take the part off the shelf atomically (booked in the usage ledger); refused when none is left.
        if (part.IsStockItem)
        {
            var taken = await _stock.ConsumeAsync(part.Id, 1, new InventoryUsageContext(
                request.SwappedByUserName ?? request.SwappedByUserId ?? "system",
                TicketId: request.AssociatedTicketId,
                MachineId: request.MachineId,
                Notes: request.Reason.ToString()), cancellationToken);
            if (!taken.Succeeded)
            {
                return new ComponentPartAssignmentResult
                {
                    Success = false,
                    Message = taken.Message ?? "The part is out of stock."
                };
            }
            if (part.StockQuantity == 0)
            {
                part.EquipmentStatus = "Installed";
            }
        }
        else
        {
            part.EquipmentStatus = "Operational";
        }
        part.MachineId = request.MachineId;

        MachineComponent targetComponent;
        bool isNewSlot = false;
        ComponentPartHistory history;

        if (request.ExistingComponentId.HasValue && request.ExistingComponentId.Value != Guid.Empty)
        {
            // The slot must belong to the (tenant-visible) target machine: a slot id of another machine,
            // possibly another organization's, is "not found on machine".
            var existing = await _context.MachineComponents
                .Include(c => c.CurrentPart)
                .FirstOrDefaultAsync(c => c.Id == request.ExistingComponentId.Value && c.MachineId == request.MachineId, cancellationToken);

            if (existing == null)
            {
                return new ComponentPartAssignmentResult
                {
                    Success = false,
                    Message = $"Existing component slot with ID {request.ExistingComponentId.Value} not found on machine."
                };
            }

            var previousPart = existing.CurrentPart;
            if (previousPart != null)
            {
                // Its disposition (back to stock, scrapped, under repair) changes the previous part's row.
                TenantWriteScope.EnsureMayChange(_context, previousPart.OrganizationId);
                if (request.PreviousPartDisposition == PartDisposition.ReturnedToStock)
                {
                    previousPart.MachineId = null;
                    previousPart.IsStockItem = true;
                    previousPart.StockQuantity = (previousPart.StockQuantity ?? 0) + 1;
                    previousPart.EquipmentStatus = "InStock";
                }
                else if (request.PreviousPartDisposition == PartDisposition.Scrapped)
                {
                    previousPart.EquipmentStatus = "Scrapped";
                }
                else if (request.PreviousPartDisposition == PartDisposition.SentForRepair)
                {
                    previousPart.EquipmentStatus = "UnderRepair";
                }
            }

            history = new ComponentPartHistory
            {
                Id = Guid.NewGuid(),
                ComponentId = existing.Id,
                MachineId = request.MachineId,
                SwappedAt = DateTimeOffset.UtcNow,
                SwappedByUserId = request.SwappedByUserId ?? string.Empty,
                SwappedByUserName = request.SwappedByUserName,
                PreviousPartId = existing.CurrentPartId,
                PreviousPartSerialNumber = existing.CurrentPart?.SerialNumber,
                NewPartId = part.Id,
                NewPartSerialNumber = part.SerialNumber,
                Reason = request.Reason,
                PreviousPartDisposition = request.PreviousPartDisposition,
                AssociatedTicketId = request.AssociatedTicketId,
                Notes = request.Notes
            };

            existing.CurrentPartId = part.Id;
            existing.UpdatedAt = DateTimeOffset.UtcNow;

            if (request.EplanCadRef != null)
            {
                existing.EplanCadRefJson = JsonSerializer.Serialize(request.EplanCadRef);
            }

            if (request.AdditionalTags != null && request.AdditionalTags.Count > 0)
            {
                existing.Tags = existing.Tags.Union(request.AdditionalTags).Distinct().ToList();
            }

            _context.ComponentPartHistories.Add(history);
            targetComponent = existing;
        }
        else
        {
            isNewSlot = true;
            var tags = new List<string>();

            if (request.ComponentRecipeId.HasValue)
            {
                var recipe = await _context.ComponentRecipes.FirstOrDefaultAsync(r => r.Id == request.ComponentRecipeId.Value, cancellationToken);
                if (recipe != null && recipe.AutoTags != null)
                {
                    tags.AddRange(recipe.AutoTags);
                }
            }

            if (request.AdditionalTags != null)
            {
                tags.AddRange(request.AdditionalTags);
            }

            string slotId = !string.IsNullOrWhiteSpace(request.NewComponentSlotIdentifier)
                ? request.NewComponentSlotIdentifier
                : $"SLOT-{Guid.NewGuid().ToString()[..6].ToUpper()}";

            targetComponent = new MachineComponent
            {
                Id = Guid.NewGuid(),
                MachineId = request.MachineId,
                Name = !string.IsNullOrWhiteSpace(request.NewComponentName) ? request.NewComponentName : part.Name,
                FunctionalSlotIdentifier = slotId,
                Category = request.Category,
                ComponentRecipeId = request.ComponentRecipeId,
                CurrentPartId = part.Id,
                Tags = tags.Distinct().ToList(),
                InstalledAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                EplanCadRefJson = request.EplanCadRef != null ? JsonSerializer.Serialize(request.EplanCadRef) : null
            };

            history = new ComponentPartHistory
            {
                Id = Guid.NewGuid(),
                ComponentId = targetComponent.Id,
                MachineId = request.MachineId,
                SwappedAt = DateTimeOffset.UtcNow,
                SwappedByUserId = request.SwappedByUserId ?? string.Empty,
                SwappedByUserName = request.SwappedByUserName,
                PreviousPartId = null,
                PreviousPartSerialNumber = null,
                NewPartId = part.Id,
                NewPartSerialNumber = part.SerialNumber,
                Reason = PartSwapReason.InitialCommissioning,
                PreviousPartDisposition = PartDisposition.RetainedForAnalysis,
                AssociatedTicketId = request.AssociatedTicketId,
                Notes = request.Notes ?? "Initial component slot installation"
            };

            _context.MachineComponents.Add(targetComponent);
            _context.ComponentPartHistories.Add(history);
        }

        // Add journal record to MachineServiceLog
        var serviceLog = new MachineServiceLog
        {
            Id = Guid.NewGuid(),
            MachineId = request.MachineId,
            Timestamp = DateTimeOffset.UtcNow,
            Author = (!string.IsNullOrWhiteSpace(request.SwappedByUserName) ? request.SwappedByUserName : request.SwappedByUserId) ?? string.Empty,
            EntryType = "PartReplacement",
            Summary = isNewSlot
                ? $"New component slot '{targetComponent.FunctionalSlotIdentifier}' added with part {part.SerialNumber ?? part.Name}"
                : $"Part replaced on slot '{targetComponent.FunctionalSlotIdentifier}' with part {part.SerialNumber ?? part.Name}",
            Details = request.Notes,
            LinkedTicketId = request.AssociatedTicketId
        };
        _context.MachineServiceLogs.Add(serviceLog);

        await _context.SaveChangesAsync(cancellationToken);

        return new ComponentPartAssignmentResult
        {
            Success = true,
            Message = isNewSlot ? "New component slot created and part assigned." : "Part swapped successfully on existing slot.",
            ComponentId = targetComponent.Id,
            PartId = part.Id,
            HistoryRecordId = history.Id,
            IsNewComponentCreated = isNewSlot
        };
    }

    /// <summary>
    /// Components carry no organization: they are visible exactly when their machine is (the tenant filter
    /// on <c>Machines</c> applies inside the subquery).
    /// </summary>
    private IQueryable<MachineComponent> VisibleComponents() =>
        _context.MachineComponents.Where(c => _context.Machines.Any(m => m.Id == c.MachineId));

    public async Task<List<ComponentPartHistoryDto>> GetComponentPartHistoryAsync(Guid componentId, CancellationToken cancellationToken = default)
    {
        return await _context.ComponentPartHistories
            .AsNoTracking()
            .Where(h => h.ComponentId == componentId && VisibleComponents().Any(c => c.Id == h.ComponentId))
            .OrderByDescending(h => h.SwappedAt)
            .Select(h => new ComponentPartHistoryDto
            {
                Id = h.Id,
                ComponentId = h.ComponentId,
                MachineId = h.MachineId,
                SwappedAt = h.SwappedAt,
                SwappedByUserId = h.SwappedByUserId,
                SwappedByUserName = h.SwappedByUserName,
                PreviousPartId = h.PreviousPartId,
                PreviousPartSerialNumber = h.PreviousPartSerialNumber,
                NewPartId = h.NewPartId,
                NewPartSerialNumber = h.NewPartSerialNumber,
                Reason = h.Reason,
                PreviousPartDisposition = h.PreviousPartDisposition,
                AssociatedTicketId = h.AssociatedTicketId,
                Notes = h.Notes
            })
            .ToListAsync(cancellationToken);
    }

    public async Task<MachineComponentDto?> GetComponentByIdAsync(Guid componentId, CancellationToken cancellationToken = default)
    {
        var component = await VisibleComponents()
            .AsNoTracking()
            .Include(c => c.ComponentRecipe)
            .Include(c => c.CurrentPart)
            .Include(c => c.PartHistory)
            .FirstOrDefaultAsync(c => c.Id == componentId, cancellationToken);

        if (component == null) return null;

        return MapToDto(component);
    }

    public async Task<List<MachineComponentDto>> GetMachineComponentsAsync(Guid machineId, CancellationToken cancellationToken = default)
    {
        var list = await VisibleComponents()
            .AsNoTracking()
            .Include(c => c.ComponentRecipe)
            .Include(c => c.CurrentPart)
            .Include(c => c.PartHistory)
            .Where(c => c.MachineId == machineId)
            .OrderBy(c => c.FunctionalSlotIdentifier)
            .ToListAsync(cancellationToken);

        return list.Select(MapToDto).ToList();
    }

    private static MachineComponentDto MapToDto(MachineComponent component)
    {
        EplanCadReference? eplanRef = null;
        if (!string.IsNullOrWhiteSpace(component.EplanCadRefJson))
        {
            try
            {
                eplanRef = JsonSerializer.Deserialize<EplanCadReference>(component.EplanCadRefJson);
            }
            catch (JsonException)
            {
                // Unreadable stored CAD reference: mapped as none.
            }
        }

        JsonDocument? attributes = null;
        if (!string.IsNullOrWhiteSpace(component.AttributesJson))
        {
            try
            {
                attributes = JsonDocument.Parse(component.AttributesJson);
            }
            catch (JsonException)
            {
                // Unreadable stored attributes: mapped as none.
            }
        }

        return new MachineComponentDto
        {
            Id = component.Id,
            MachineId = component.MachineId,
            Name = component.Name,
            FunctionalSlotIdentifier = component.FunctionalSlotIdentifier,
            Category = component.Category,
            ComponentRecipeId = component.ComponentRecipeId,
            ComponentRecipeCode = component.ComponentRecipe?.RecipeCode,
            CurrentPartId = component.CurrentPartId,
            CurrentPartSerialNumber = component.CurrentPart?.SerialNumber,
            Tags = component.Tags,
            Attributes = attributes,
            EplanCadRef = eplanRef,
            InstalledAt = component.InstalledAt,
            UpdatedAt = component.UpdatedAt,
            PartHistory = component.PartHistory.Select(h => new ComponentPartHistoryDto
            {
                Id = h.Id,
                ComponentId = h.ComponentId,
                MachineId = h.MachineId,
                SwappedAt = h.SwappedAt,
                SwappedByUserId = h.SwappedByUserId,
                SwappedByUserName = h.SwappedByUserName,
                PreviousPartId = h.PreviousPartId,
                PreviousPartSerialNumber = h.PreviousPartSerialNumber,
                NewPartId = h.NewPartId,
                NewPartSerialNumber = h.NewPartSerialNumber,
                Reason = h.Reason,
                PreviousPartDisposition = h.PreviousPartDisposition,
                AssociatedTicketId = h.AssociatedTicketId,
                Notes = h.Notes
            }).OrderByDescending(h => h.SwappedAt).ToList()
        };
    }
}
