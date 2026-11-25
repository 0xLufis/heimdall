namespace Heimdall.Infrastructure.Services;

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Telemetry;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Infrastructure.Services.ErrorCatalog;

public class MachineRaisedTicketService : IMachineRaisedTicketService
{
    private readonly AppDbContext _context;
    private readonly IDelegationRecipeService _delegationService;

    public MachineRaisedTicketService(AppDbContext context, IDelegationRecipeService delegationService)
    {
        _context = context;
        _delegationService = delegationService;
    }

    public async Task<MachineRaisedTicketResponseDto> CreateMachineRaisedTicketAsync(
        MachineRaisedTicketRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var machine = await _context.Machines.FirstOrDefaultAsync(m => m.Id == request.MachineId, cancellationToken);
        if (machine == null)
        {
            throw new KeyNotFoundException($"Machine with ID '{request.MachineId}' was not found.");
        }

        MachineComponent? targetComponent = null;
        if (request.TargetComponentId.HasValue && request.TargetComponentId.Value != Guid.Empty)
        {
            targetComponent = await _context.MachineComponents
                .FirstOrDefaultAsync(c => c.Id == request.TargetComponentId.Value, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(request.TargetComponentDeviceTag))
        {
            var deviceTag = request.TargetComponentDeviceTag.Trim();
            targetComponent = await _context.MachineComponents
                .FirstOrDefaultAsync(c => c.MachineId == request.MachineId &&
                                         (c.FunctionalSlotIdentifier == deviceTag ||
                                         (c.EplanCadRefJson != null && c.EplanCadRefJson.Contains(deviceTag))), cancellationToken);
        }

        // The reported code (legacy alarm code, number, name; optionally the catalog revision the PLC was built
        // against), resolved to the error definition version it meant before anything reads it.
        var reference = ErrorReference.From(request.AlarmCode, request.ErrorNumber, request.ErrorName, request.CatalogVersion, request.ErrorVersion);
        var resolution = await ErrorCodeResolver.ResolveAsync(_context, machine.OrganizationId, reference, cancellationToken);
        var alarmCode = !string.IsNullOrWhiteSpace(request.AlarmCode)
            ? request.AlarmCode.Trim()
            : resolution.Snapshot?.ErrorCode ?? reference.Name ?? reference.Number?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        var dispatchCode = resolution.Snapshot?.ErrorCode ?? alarmCode;

        // Determine discipline based on alarm and target component
        var discipline = DelegationDiscipline.General;
        if (targetComponent != null)
        {
            discipline = targetComponent.Category switch
            {
                ComponentCategory.Hardware => DelegationDiscipline.Mechanical,
                ComponentCategory.SoftwareBinary or
                ComponentCategory.SoftwareRuntime or
                ComponentCategory.SoftwareConfig or
                ComponentCategory.SoftwareProgram or
                ComponentCategory.SoftwareRecipe => DelegationDiscipline.Controls,
                _ => DelegationDiscipline.General
            };
        }

        if (dispatchCode.Contains("PLC", StringComparison.OrdinalIgnoreCase) ||
            dispatchCode.Contains("COMM", StringComparison.OrdinalIgnoreCase) ||
            dispatchCode.Contains("NET", StringComparison.OrdinalIgnoreCase))
        {
            discipline = DelegationDiscipline.Controls;
        }
        else if (dispatchCode.Contains("ELEC", StringComparison.OrdinalIgnoreCase) ||
                 dispatchCode.Contains("FUSE", StringComparison.OrdinalIgnoreCase) ||
                 dispatchCode.Contains("VOLT", StringComparison.OrdinalIgnoreCase))
        {
            discipline = DelegationDiscipline.Electrical;
        }

        // Determine current schedule type based on plant hour
        var now = DateTimeOffset.UtcNow;
        var scheduleType = WorkerScheduleType.Shift;
        if (now.Hour is < 6 or >= 22)
        {
            scheduleType = WorkerScheduleType.OnCall;
        }

        // Determine technology and resolve responsible personnel
        string? tech = machine.Technologies?.FirstOrDefault() ?? machine.MachineType;
        var resolved = await _delegationService.ResolvePersonnelForMachineAsync(
            request.MachineId,
            discipline,
            scheduleType,
            tech,
            cancellationToken);

        string effectiveAssignee = resolved.EffectiveAssigneeName
            ?? resolved.EffectiveAssigneeId
            ?? resolved.EffectiveGroupName
            ?? machine.PreferredTechnicianName
            ?? machine.PreferredTechnicianId
            ?? "Unassigned";

        string title = !string.IsNullOrWhiteSpace(request.Title)
            ? request.Title
            : resolution.Snapshot != null
                ? $"[AUTO-ALARM] {resolution.Snapshot.ErrorCode}: {resolution.Snapshot.ShortDescription} on {machine.Name}"
                : $"[AUTO-ALARM] {alarmCode} on {machine.Name}";

        var ticket = new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            Title = title,
            Description = request.Description ?? $"Automated alarm {alarmCode} raised by controller {request.ControllerSource ?? "PLC"}.",
            Status = "Open",
            Priority = string.IsNullOrWhiteSpace(request.Priority) ? "High" : request.Priority,
            IsLineStop = request.IsLineStop,
            OriginatorType = "MachineAutomatic",
            IssueType = "Maintenance",
            MachineId = request.MachineId,
            TargetComponentId = targetComponent?.Id ?? request.TargetComponentId,
            TargetComponentBmk = request.TargetComponentDeviceTag ?? targetComponent?.FunctionalSlotIdentifier,
            AlarmCode = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(alarmCode, 128),
            ReportedErrorNumber = request.ErrorNumber,
            ReportedErrorName = ErrorReference.NormalizeName(request.ErrorName),
            ReportedCatalogRevision = request.CatalogVersion,
            ReportedErrorVersion = request.ErrorVersion,
            ErrorResolution = reference.IsEmpty ? null : resolution.Kind,
            ErrorDefinitionId = resolution.DefinitionId,
            ErrorDefinitionVersion = resolution.Version,
            ErrorCatalogRevision = reference.IsEmpty ? null : resolution.CatalogRevision,
            ControllerSource = request.ControllerSource,
            AffectedComponentIdsJson = request.AffectedComponentIds != null ? JsonSerializer.Serialize(request.AffectedComponentIds) : null,
            TelemetryProbesJson = request.Probes != null ? JsonSerializer.Serialize(request.Probes) : null,
            AssignedTo = effectiveAssignee,
            ReservedBy = resolved.EffectiveAssigneeId,
            OrganizationId = machine.OrganizationId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        ticket.SlaDueAt = (await TicketSlaPolicy.LoadAsync(_context, cancellationToken)).DueAt(ticket.Priority, ticket.CreatedAt);

        _context.MaintenanceTickets.Add(ticket);

        // Add service log to Machine journal
        var serviceLog = new MachineServiceLog
        {
            Id = Guid.NewGuid(),
            MachineId = request.MachineId,
            Timestamp = DateTimeOffset.UtcNow,
            Author = request.ControllerSource ?? "MachineController",
            EntryType = "EmergencyRepair",
            Summary = $"Machine-raised incident ticket created: {ticket.Title}",
            Details = $"Alarm: {alarmCode}, Priority: {ticket.Priority}, Assigned: {effectiveAssignee}",
            LinkedTicketId = ticket.Id
        };
        _context.MachineServiceLogs.Add(serviceLog);

        await _context.SaveChangesAsync(cancellationToken);

        return new MachineRaisedTicketResponseDto
        {
            TicketId = ticket.Id,
            TicketNumber = ticket.TicketNumber,
            TicketTitle = ticket.Title,
            Status = ticket.Status,
            AssignedTo = ticket.AssignedTo,
            AssignedGroupName = resolved.EffectiveGroupName,
            IsEscalated = ticket.IsEscalated,
            DelegationRecipeName = resolved.RecipeName,
            CreatedAt = ticket.CreatedAt,
            ErrorResolution = ticket.ErrorResolution,
            ErrorDefinitionId = ticket.ErrorDefinitionId,
            ErrorDefinitionVersion = ticket.ErrorDefinitionVersion,
            ErrorCatalogRevision = ticket.ErrorCatalogRevision
        };
    }
}
