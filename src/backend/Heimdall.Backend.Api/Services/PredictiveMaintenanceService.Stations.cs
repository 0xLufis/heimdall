using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

// Station views: line KPIs, station telemetry overlays and the fleet station list.
public partial class PredictiveMaintenanceService
{
    // ------------------------------------------------------------------ line KPIs

    /// <summary>
    /// Line KPIs grouped by each machine's line: its line machine group, else the legacy line text
    /// on the machine. Incident metrics come from tickets in the last <see cref="IncidentWindow"/>;
    /// OEE / A / P / Q are the mean over the line's stations that report them (null when none do).
    /// Machines without a line and lines without machines are not listed.
    /// </summary>
    public async Task<List<LineKpiDto>> GetLineKpisAsync(CancellationToken cancellationToken = default)
    {
        var allMachines = await _assetRepository.GetMachinesAsync();
        if (allMachines.Count == 0) return new();

        var hierarchy = await LoadHierarchyAsync(cancellationToken);
        var lines = allMachines
            .Select(m => (Machine: m, Line: hierarchy.Resolve(m).Line))
            .Where(x => x.Line.IsAssigned)
            .GroupBy(x => x.Line.Key!, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (lines.Count == 0) return new();

        var now = DateTimeOffset.UtcNow;
        var tickets = (await LoadTicketsAsync(cancellationToken))
            .Where(t => t.MachineId.HasValue && now - t.CreatedAt <= IncidentWindow)
            .ToList();

        var result = new List<LineKpiDto>();
        foreach (var line in lines)
        {
            var ids = line.Select(x => x.Machine.Id).ToHashSet();
            var lineTickets = tickets.Where(t => ids.Contains(t.MachineId!.Value)).ToList();
            var snapshots = new List<StationTelemetrySnapshot>();
            foreach (var x in line)
            {
                var snap = await GetSnapshotAsync(x.Machine.Id);
                if (snap != null) snapshots.Add(snap);
            }

            var level = line.First().Line;
            result.Add(new LineKpiDto
            {
                LineId = line.Key,
                LineName = level.Name ?? line.Key,
                Oee = MeanOrNull(snapshots.Select(s => s.EffectiveOee)),
                Availability = MeanOrNull(snapshots.Select(s => s.Availability)),
                Performance = MeanOrNull(snapshots.Select(s => s.Performance)),
                Quality = MeanOrNull(snapshots.Select(s => s.EffectiveQuality)),
                MtbfHours = MtbfHours(lineTickets),
                MttrMinutes = MttrMinutes(lineTickets),
                IncidentCount = lineTickets.Count
            });
        }
        return result.OrderBy(l => l.LineName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // ------------------------------------------------------------------ station overlays

    private static void FillStationKpi(
        StationKpiDto dto, Machine m, HierarchyLevel line, StationTelemetrySnapshot? snap,
        IReadOnlyCollection<TicketFact> openTickets, DateTimeOffset now, DateTimeOffset? lastDataAt)
    {
        dto.StationId = m.Id.ToString();
        dto.Handle = TelemetryIngestionService.StationHandle(m);
        dto.Name = MachineLabel(m);
        dto.LineId = line.Id?.ToString();
        dto.LineName = line.Name;
        dto.Oee = snap?.EffectiveOee;
        dto.Availability = snap?.Availability;
        dto.Performance = snap?.Performance;
        dto.Quality = snap?.EffectiveQuality;
        dto.Yield = snap?.Yield;
        dto.PartsPerHour = snap?.PartsPerHour;
        dto.TargetPartsPerHour = snap?.TargetPartsPerHour;
        dto.CycleTimeSeconds = snap?.EffectiveCycleTimeSeconds;
        dto.TargetCycleTimeSeconds = snap?.TargetCycleTimeSeconds;
        dto.TotalPartsProduced = snap?.TotalPartsProduced;
        dto.ScrapParts = snap?.ScrapParts;
        dto.VibrationMmS = snap?.VibrationMmS;
        dto.SpindleRpm = snap?.SpindleRpm;
        dto.CycleTimeMs = snap?.CycleTimeMs;
        dto.PowerKw = snap?.PowerKw;
        dto.TemperatureC = snap?.TemperatureC;
        dto.FrequencyHz = snap?.FrequencyHz;
        dto.OperationalStatus = snap?.OperationalStatus
            ?? (string.Equals(m.Status, "maintenance", StringComparison.OrdinalIgnoreCase) ? "MAINTENANCE" : "UNKNOWN");
        dto.ActiveTicketCount = openTickets.Count;
        dto.CriticalTicketCount = openTickets.Count(t => t.Priority == "Critical");
        dto.HasSlaBreach = openTickets.Any(t => t.IsSlaBreached(now));
        dto.LastTelemetryAt = lastDataAt;
    }

    /// <summary>
    /// Station overlays for the plant map: one entry per (tenant-visible) machine. Production
    /// values come from the station's telemetry snapshot and are null until its PLC reports them;
    /// ticket counts and SLA breach come from stored maintenance tickets.
    /// </summary>
    public async Task<List<StationKpiDto>> GetStationTelemetryKpisAsync(string? lineId = null, string? stationId = null, CancellationToken cancellationToken = default)
    {
        var machines = await _assetRepository.GetMachinesAsync();
        if (machines.Count == 0) return new();

        var hierarchy = await LoadHierarchyAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var openByMachine = (await LoadTicketsAsync(cancellationToken))
            .Where(t => t.MachineId.HasValue && t.IsOpen)
            .GroupBy(t => t.MachineId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());

        var result = new List<StationKpiDto>();
        foreach (var m in machines)
        {
            var handle = TelemetryIngestionService.StationHandle(m);
            var line = hierarchy.Resolve(m).Line;

            if (!string.IsNullOrWhiteSpace(lineId) &&
                !string.Equals(line.Id?.ToString(), lineId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(line.Name, lineId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrWhiteSpace(stationId) &&
                !string.Equals(m.Id.ToString(), stationId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(handle, stationId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(m.CustomIdentifier, stationId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var snap = await GetSnapshotAsync(m.Id);
            var open = openByMachine.TryGetValue(m.Id, out var list) ? list : new List<TicketFact>();
            var dto = new StationKpiDto();
            FillStationKpi(dto, m, line, snap, open, now, await LastDataAtAsync(m.Id, snap, cancellationToken));
            result.Add(dto);
        }
        return result;
    }

    // ------------------------------------------------------------------ fleet station list

    /// <summary>
    /// Fleet analytics rows: one per (tenant-visible) machine with its hierarchy, organization,
    /// type, latest telemetry snapshot, ticket figures for <paramref name="window"/> and the
    /// connectivity of its controllers. Decommissioned / dismantled machines are left out unless
    /// asked for. Nothing is cached across requests (tenant-scoped data).
    /// </summary>
    public async Task<FleetStationsDto> GetFleetStationsAsync(
        TimeSpan? window = null,
        bool includeDecommissioned = false,
        StationFreshnessOptions? freshness = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveWindow = NormalizeWindow(window);
        var options = freshness ?? StationFreshnessOptions.Default;
        var now = _clock.GetUtcNow();
        var windowStart = now - effectiveWindow;
        var perStation = options.FixedThreshold is not { } fixedThreshold || fixedThreshold <= TimeSpan.Zero;

        var result = new FleetStationsDto
        {
            GeneratedAt = now,
            WindowDays = (int)Math.Round(effectiveWindow.TotalDays),
            WindowStart = windowStart,
            TelemetryStaleAfterSeconds = (int)Math.Round(options.StaleAfter(null).TotalSeconds),
            StaleAfterMissedSamples = perStation ? options.MissedSamples : null,
            StaleFloorSeconds = perStation ? options.Floor.TotalSeconds : null,
            StaleCeilingSeconds = perStation ? options.Ceiling.TotalSeconds : null,
            ControllerOnlineWindowSeconds = (int)ControllerOnlineWindow.TotalSeconds,
            CriticalSlaHours = _db != null
                ? (await Heimdall.Infrastructure.Services.TicketSlaPolicy.LoadAsync(_db, cancellationToken)).CriticalHours
                : Heimdall.Infrastructure.Services.TicketSlaPolicy.Default.CriticalHours
        };

        var machines = (await _assetRepository.GetMachinesAsync())
            .Where(m => includeDecommissioned || !IsDecommissioned(m))
            .ToList();
        if (machines.Count == 0) return result;

        var arrivalsById = _freshnessView != null
            ? await _freshnessView.GetManyAsync(machines.Select(m => m.Id), cancellationToken)
            : new Dictionary<Guid, StationArrivals>();
        var runtimeRanges = _history != null
            ? await _history.GetRangesAsync(machines.Select(m => m.Id).ToList(), "machine_hours", windowStart, cancellationToken)
            : new Dictionary<Guid, (double Min, double Max)>();
        var hierarchy = await LoadHierarchyAsync(cancellationToken);
        var ticketsByMachine = (await LoadTicketsAsync(cancellationToken))
            .Where(t => t.MachineId.HasValue)
            .ToLookup(t => t.MachineId!.Value);
        var controllersByMachine = new Dictionary<Guid, List<ControllerFact>>();
        foreach (var controller in await LoadControllersAsync(cancellationToken))
        {
            foreach (var machineId in controller.MachineIds.Distinct())
            {
                if (!controllersByMachine.TryGetValue(machineId, out var list))
                {
                    controllersByMachine[machineId] = list = new List<ControllerFact>();
                }
                list.Add(controller);
            }
        }
        var organizationNames = await LoadOrganizationNamesAsync(machines.Select(m => m.OrganizationId), cancellationToken);

        foreach (var m in machines)
        {
            var placement = hierarchy.Resolve(m);
            var snap = await GetSnapshotAsync(m.Id);
            var tickets = ticketsByMachine[m.Id].ToList();
            var open = tickets.Where(t => t.IsOpen).ToList();
            var inWindow = tickets.Where(t => t.CreatedAt >= windowStart).ToList();
            var controllers = controllersByMachine.TryGetValue(m.Id, out var bound) ? bound : new List<ControllerFact>();
            var lastSeen = controllers.Where(c => c.LastOnline.HasValue).Select(c => c.LastOnline!.Value).DefaultIfEmpty().Max();
            var verdict = StationFreshnessPolicy.Evaluate(snap, arrivalsById.TryGetValue(m.Id, out var arrivals) ? arrivals : _freshness.Get(m.Id), controllers.Select(c => c.Connection).ToList(), now, options);

            var dto = new FleetStationDto
            {
                MachineName = m.Name,
                CustomIdentifier = string.IsNullOrWhiteSpace(m.CustomIdentifier) ? null : m.CustomIdentifier,
                PinnedObjectHandle = string.IsNullOrWhiteSpace(m.PinnedObjectHandle) ? null : m.PinnedObjectHandle,
                OrganizationId = string.IsNullOrWhiteSpace(m.OrganizationId) ? null : m.OrganizationId,
                OrganizationName = m.OrganizationId != null && organizationNames.TryGetValue(m.OrganizationId, out var orgName) ? orgName : null,
                MachineType = string.IsNullOrWhiteSpace(m.MachineType) ? null : m.MachineType,
                LifecycleStatus = string.IsNullOrWhiteSpace(m.Status) ? "active" : m.Status.Trim().ToLowerInvariant(),
                CellType = string.IsNullOrWhiteSpace(m.CellType) ? null : m.CellType,
                ParentStationId = m.ParentMachineId?.ToString(),
                SubLineId = placement.SubLine.Id?.ToString(),
                SubLineName = placement.SubLine.Name,
                ProjectId = placement.Project.Id?.ToString(),
                ProjectName = placement.Project.Name,
                BusinessUnitId = placement.BusinessUnit.Id?.ToString(),
                BusinessUnitName = placement.BusinessUnit.Name,
                LiveState = verdict.LiveState,
                TelemetryAgeSeconds = verdict.LastDataAt is { } last ? Math.Max(0, Math.Round((now - last).TotalSeconds, 1)) : null,
                StaleAfterSeconds = Math.Round(verdict.StaleAfter.TotalSeconds, 1),
                SampleIntervalSeconds = verdict.SampleInterval is { } interval ? Math.Round(interval.TotalSeconds, 2) : null,
                IncidentCount = inWindow.Count,
                ResolvedIncidentCount = ResolutionMinutes(inWindow).Count,
                MttrMinutes = MttrMinutes(inWindow),
                DowntimeMinutes = DowntimeMinutes(inWindow),
                LastIncidentAt = tickets.Count > 0 ? tickets.Max(t => t.CreatedAt) : null,
                OldestOpenTicketAt = open.Count > 0 ? open.Min(t => t.CreatedAt) : null,
                ControllerCount = controllers.Count,
                ControllersOnline = controllers.Count(c => c.IsOnline(now)),
                ControllerLastSeenAt = lastSeen == default ? null : lastSeen
            };
            FillStationKpi(dto, m, placement.Line, snap, open, now, verdict.LastDataAt);
            dto.TotalMachineHours = snap?.TotalMachineHours;
            if (runtimeRanges.TryGetValue(m.Id, out var range) && range.Max > range.Min)
            {
                // Runtime-based MTBF: operating hours the station's own counter advanced in the window per incident.
                dto.RuntimeHoursInWindow = Math.Round(range.Max - range.Min, 2);
                dto.RuntimeMtbfHours = inWindow.Count > 0 ? Math.Round(dto.RuntimeHoursInWindow.Value / inWindow.Count, 2) : null;
            }
            result.Stations.Add(dto);
        }
        return result;
    }
}
