using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

// Fleet summary: incident KPIs, backlog and controller state across the fleet.
public partial class PredictiveMaintenanceService
{
    // ------------------------------------------------------------------ fleet summary

    /// <summary>
    /// Fleet maintenance figures. Not cached across requests: the repositories are tenant-scoped,
    /// so a shared cache entry would leak one organization's summary to another.
    /// </summary>
    public async Task<FleetSummaryDto> GetFleetSummaryAsync(TimeSpan? window = null, CancellationToken cancellationToken = default)
    {
        var effectiveWindow = NormalizeWindow(window);
        var machines = await _assetRepository.GetMachinesAsync();
        var controllers = await LoadControllersAsync(cancellationToken);
        var tickets = await LoadTicketsAsync(cancellationToken);
        var stockItems = await _assetRepository.GetStockAsync();
        var hierarchy = await LoadHierarchyAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var openTickets = tickets.Where(t => t.IsOpen).ToList();
        var windowTickets = tickets.Where(t => now - t.CreatedAt <= effectiveWindow).ToList();

        var controllersOnline = controllers.Count(c => c.IsOnline(now));

        var backlog = new BacklogAgeDto
        {
            Under24Hours = openTickets.Count(t => (now - t.CreatedAt).TotalHours < 24),
            OneToThreeDays = openTickets.Count(t => (now - t.CreatedAt).TotalHours >= 24 && (now - t.CreatedAt).TotalDays < 3),
            OverThreeDays = openTickets.Count(t => (now - t.CreatedAt).TotalDays >= 3),
            CriticalBreached = openTickets.Count(t => t.IsSlaBreached(now))
        };

        var depleted = stockItems
            .Where(s => s.MinStockThreshold.HasValue && (s.StockQuantity ?? 0) <= s.MinStockThreshold.Value)
            .ToList();
        var depletedStock = depleted
            // Out of stock first, then the largest shortfall against the minimum.
            .OrderBy(s => (s.StockQuantity ?? 0) == 0 ? 0 : 1)
            .ThenByDescending(s => (s.MinStockThreshold ?? 0) - (s.StockQuantity ?? 0))
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Take(StockDepletionLimit)
            .Select(s => new StockDepletionItemDto
            {
                PartNumber = s.SerialNumber ?? s.Name,
                Description = s.DisplayName ?? s.Name,
                CurrentStock = s.StockQuantity ?? 0,
                MinStockThreshold = s.MinStockThreshold ?? 0,
                Criticality = (s.StockQuantity ?? 0) == 0 ? "Critical" : "Warning"
            })
            .ToList();

        var machineById = machines.GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.First());

        // SLA: compliance over the window's tickets that have a due date (met = resolved by it, or
        // open and not yet due); warnings for open tickets that are breached or in the last
        // TicketSlaPolicy.AtRiskRemainingFraction of their window.
        var slaPolicy = _db != null ? await Heimdall.Infrastructure.Services.TicketSlaPolicy.LoadAsync(_db, cancellationToken) : Heimdall.Infrastructure.Services.TicketSlaPolicy.Default;
        var slaTickets = windowTickets.Where(t => t.SlaDueAt.HasValue).ToList();
        var slaMissed = slaTickets.Count(t => t.MissedSla(now) == true);
        var slaWarnings = openTickets
            .Where(t => t.SlaDueAt.HasValue)
            .Select(t =>
            {
                var due = t.SlaDueAt!.Value;
                var window = due - t.CreatedAt;
                var remaining = due - now;
                string? state = remaining < TimeSpan.Zero ? "Breached"
                    : window > TimeSpan.Zero && remaining.TotalMinutes < window.TotalMinutes * Heimdall.Infrastructure.Services.TicketSlaPolicy.AtRiskRemainingFraction ? "AtRisk"
                    : null;
                return (Ticket: t, Due: due, Remaining: remaining, State: state);
            })
            .Where(x => x.State != null)
            .OrderBy(x => x.Due)
            .Select(x => new SlaWarningDto
            {
                TicketId = x.Ticket.Id,
                Title = x.Ticket.Title,
                Priority = x.Ticket.Priority,
                MachineId = x.Ticket.MachineId,
                MachineName = x.Ticket.MachineId is { } mid && machineById.TryGetValue(mid, out var wm) ? MachineLabel(wm) : null,
                SlaDueAt = x.Due,
                MinutesRemaining = Math.Round(x.Remaining.TotalMinutes, 1),
                State = x.State!
            })
            .ToList();

        var topFaulting = windowTickets
            .Where(t => t.MachineId.HasValue && machineById.ContainsKey(t.MachineId.Value))
            .GroupBy(t => t.MachineId!.Value)
            .OrderByDescending(g => g.Count())
            .ThenByDescending(g => g.Count(t => t.IsOpen))
            .ThenBy(g => MachineLabel(machineById[g.Key]), StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .Select(g =>
            {
                var m = machineById[g.Key];
                return new TopFaultingMachineDto
                {
                    MachineId = m.Id.ToString(),
                    Name = MachineLabel(m),
                    Identifier = string.IsNullOrWhiteSpace(m.CustomIdentifier) ? m.Name : m.CustomIdentifier,
                    Line = hierarchy.Resolve(m).Line.Name ?? string.Empty,
                    IncidentCount = g.Count(),
                    OpenTicketCount = g.Count(t => t.IsOpen),
                    TotalDowntimeMinutes = DowntimeMinutes(g),
                    PrimaryAlarmCode = g.Where(t => !string.IsNullOrWhiteSpace(t.AlarmCode))
                        .GroupBy(t => t.AlarmCode!)
                        .OrderByDescending(a => a.Count())
                        .ThenBy(a => a.Key, StringComparer.Ordinal)
                        .Select(a => a.Key)
                        .FirstOrDefault() ?? string.Empty
                };
            })
            .ToList();

        return new FleetSummaryDto
        {
            GeneratedAt = now,
            WindowDays = (int)Math.Round(effectiveWindow.TotalDays),
            TotalMachines = machines.Count,
            ControllerCount = controllers.Count,
            ControllersOnline = controllersOnline,
            ControllerOnlinePercentage = controllers.Count > 0 ? Math.Round(controllersOnline * 100.0 / controllers.Count, 1) : null,
            ControllerOnlineWindowSeconds = (int)ControllerOnlineWindow.TotalSeconds,
            IncidentCount = windowTickets.Count,
            ResolvedIncidentCount = ResolutionMinutes(windowTickets).Count,
            AverageMttrMinutes = MttrMinutes(windowTickets),
            AverageMtbfHours = MtbfHours(windowTickets),
            MtbfMachineCount = RepeatIncidentGapsHours(windowTickets).Count,
            CriticalSlaHours = slaPolicy.CriticalHours,
            SlaTicketCount = slaTickets.Count,
            SlaBreachedCount = slaMissed,
            SlaCompliancePercentage = slaTickets.Count > 0 ? Math.Round((slaTickets.Count - slaMissed) * 100.0 / slaTickets.Count, 1) : null,
            SlaWarningTotal = slaWarnings.Count,
            SlaWarnings = slaWarnings.Take(SlaWarningLimit).ToList(),
            TopFaultingMachines = topFaulting,
            MaintenanceBacklog = backlog,
            StockDepletion = depletedStock,
            StockDepletionTotal = depleted.Count
        };
    }
}
