using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

/// <summary>
/// Predictive maintenance analytics computed exclusively from stored data:
/// <list type="bullet">
///   <item>Machines, stock and controllers from the (tenant-filtered) repositories.</item>
///   <item>Maintenance tickets for incident counts, MTTR, repeat-incident interval and backlog.</item>
///   <item>Station telemetry snapshots (distributed cache, written by <see cref="TelemetryIngestionService"/>)
///   for OEE / availability / performance / quality / throughput.</item>
///   <item>The Lua telemetry ring buffer (<see cref="ILuaPlantDataProvider"/>, fed by ingestion) for trend series.</item>
///   <item>Machine groups (and their membership rows) for the business unit / project / line / sub-line of a machine.</item>
/// </list>
/// Values without a data source are returned as null / empty collections; nothing is synthesized.
/// </summary>
public partial class PredictiveMaintenanceService : IPredictiveMaintenanceService
{
    /// <summary>Default look-back window for incident-based KPIs (MTTR, repeat interval, incident counts, top faulting).</summary>
    public static readonly TimeSpan IncidentWindow = TimeSpan.FromDays(30);

    /// <summary>Longest look-back window a caller may request.</summary>
    public static readonly TimeSpan MaxIncidentWindow = TimeSpan.FromDays(365);

    /// <summary>
    /// Fallback SLA rule for tickets stored before due dates existed (no <see cref="MaintenanceTicket.SlaDueAt"/>):
    /// an open Critical ticket older than this is breached. Tickets with a due date are breached once it passed.
    /// </summary>
    public static readonly TimeSpan CriticalSlaWindow = TimeSpan.FromHours(12);

    /// <summary>SLA warnings listed in the fleet summary (the totals are reported separately).</summary>
    private const int SlaWarningLimit = 20;

    /// <summary>A controller whose agent reported within this window counts as online.</summary>
    public static readonly TimeSpan ControllerOnlineWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Stale threshold of a station whose sample interval is not known on this instance (see
    /// <see cref="StationFreshnessOptions.Fallback"/>): without arrivals only the snapshot timestamp
    /// is known, which an unchanged block refreshes once per keep-alive (10 s by default).
    /// </summary>
    public static readonly TimeSpan DefaultTelemetryStaleAfter = TimeSpan.FromSeconds(60);

    /// <summary>Samples the telemetry history keeps per station metric (see DbPlantDataProvider).</summary>
    public const int TrendBufferCapacity = 200;

    /// <summary>Stock items listed in the fleet summary (the total is reported separately).</summary>
    private const int StockDepletionLimit = 8;

    private readonly IAssetRepository _assetRepository;
    private readonly IControllerRepository _controllerRepository;
    private readonly IMaintenanceTicketRepository _ticketRepository;
    private readonly ICacheService _cache;
    private readonly ILogger<PredictiveMaintenanceService> _logger;
    private readonly IMachineGroupRepository? _groupRepository;
    private readonly ILuaPlantDataProvider? _telemetryHistory;
    private readonly AppDbContext? _db;
    private readonly IStationFreshnessTracker _freshness;
    private readonly Heimdall.Backend.Api.Services.TelemetryHistory.ITelemetryHistoryReader? _history;
    private readonly IStationFreshnessView? _freshnessView;
    private readonly TimeProvider _clock;

    public PredictiveMaintenanceService(
        IAssetRepository assetRepository,
        IControllerRepository controllerRepository,
        IMaintenanceTicketRepository ticketRepository,
        ICacheService cache,
        ILogger<PredictiveMaintenanceService> logger,
        IMachineGroupRepository? groupRepository = null,
        ILuaPlantDataProvider? telemetryHistory = null,
        AppDbContext? db = null,
        IStationFreshnessTracker? freshness = null,
        TimeProvider? clock = null,
        Heimdall.Backend.Api.Services.TelemetryHistory.ITelemetryHistoryReader? history = null,
        IStationFreshnessView? freshnessView = null)
    {
        _history = history;
        _freshnessView = freshnessView;
        _assetRepository = assetRepository;
        _controllerRepository = controllerRepository;
        _ticketRepository = ticketRepository;
        _cache = cache;
        _logger = logger;
        _groupRepository = groupRepository;
        _telemetryHistory = telemetryHistory;
        _db = db;
        _freshness = freshness ?? StationFreshnessTracker.Shared;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Computes statistical Z-scores across a telemetry sample and identifies anomalies.
    /// Flags points with |z| > 2.5 (Warning) and |z| > 3.0 (Critical).
    /// </summary>
    public List<AnomalyDetailDto> DetectAnomalies(string metricName, List<TelemetryPointDto> points)
    {
        var anomalies = new List<AnomalyDetailDto>();
        if (points == null || points.Count < 3) return anomalies;

        double mean = points.Average(p => p.Value);
        double sumSquares = points.Sum(p => Math.Pow(p.Value - mean, 2));
        double stdDev = Math.Sqrt(sumSquares / points.Count);

        if (stdDev < 0.0001) return anomalies; // No variance

        foreach (var p in points)
        {
            double z = (p.Value - mean) / stdDev;
            p.ZScore = Math.Round(z, 2);

            if (Math.Abs(z) > 2.5)
            {
                p.IsAnomaly = true;
                string severity = Math.Abs(z) > 3.0 ? "Critical" : "Warning";
                anomalies.Add(new AnomalyDetailDto
                {
                    Timestamp = p.Timestamp,
                    Metric = metricName,
                    Value = Math.Round(p.Value, 2),
                    ExpectedValue = Math.Round(mean, 2),
                    ZScore = Math.Round(z, 2),
                    Severity = severity,
                    Description = $"{metricName} deviated by {z:F1} standard deviations from mean ({mean:F1})."
                });
            }
        }

        return anomalies;
    }

    /// <summary>
    /// Heuristic health score (0-100) from real counts: -6.5 per recent anomaly, -12 per open ticket.
    /// </summary>
    public double CalculateHealthIndex(string machineId, int recentAnomalyCount, int openTicketCount)
    {
        double health = 100.0 - Math.Max(0, recentAnomalyCount) * 6.5 - Math.Max(0, openTicketCount) * 12.0;
        return Math.Clamp(Math.Round(health, 1), 0.0, 100.0);
    }

    // ------------------------------------------------------------------ facts loaded from storage

    /// <summary>The ticket columns the analytics need (no navigation graphs).</summary>
    private sealed record TicketFact(
        Guid? MachineId,
        string Status,
        string Priority,
        DateTimeOffset CreatedAt,
        DateTimeOffset? ResolvedAt,
        double? LineStopDurationMinutes,
        string? AlarmCode,
        Guid Id = default,
        string Title = "",
        DateTimeOffset? SlaDueAt = null)
    {
        public bool IsOpen => Status is not ("Closed" or "Resolved");

        /// <summary>Open and past its due date (legacy tickets without one: Critical and older than <see cref="CriticalSlaWindow"/>).</summary>
        public bool IsSlaBreached(DateTimeOffset now) => IsOpen && (SlaDueAt is { } due
            ? now > due
            : Priority == "Critical" && now - CreatedAt > CriticalSlaWindow);

        /// <summary>Met or missed its due date: resolved after it, or still open after it. Null without a due date.</summary>
        public bool? MissedSla(DateTimeOffset now) => SlaDueAt is { } due ? (ResolvedAt ?? now) > due : null;
    }

    /// <summary>A client PC with the machines it controls and its agent's lifecycle connection state.</summary>
    private sealed record ControllerFact(Guid Id, DateTimeOffset? LastOnline, IReadOnlyList<Guid> MachineIds, ControllerConnection Connection = default)
    {
        public bool IsOnline(DateTimeOffset now) => LastOnline.HasValue && now - LastOnline.Value < ControllerOnlineWindow;
    }

    private static TicketFact ToFact(MaintenanceTicket t) =>
        new(t.MachineId, t.Status, t.Priority, t.CreatedAt, t.ResolvedAt, t.LineStopDurationMinutes, t.AlarmCode, t.Id, t.Title, t.SlaDueAt);

    /// <summary>
    /// Tenant-visible tickets. With a DbContext only the needed columns are read; the repository
    /// fallback (unit tests, hosts without a context) loads the full entities.
    /// </summary>
    private async Task<List<TicketFact>> LoadTicketsAsync(CancellationToken cancellationToken)
    {
        if (_db != null)
        {
            var rows = await _db.MaintenanceTickets.AsNoTracking()
                .Select(t => new { t.MachineId, t.Status, t.Priority, t.CreatedAt, t.ResolvedAt, t.LineStopDurationMinutes, t.AlarmCode, t.Id, t.Title, t.SlaDueAt })
                .ToListAsync(cancellationToken);
            return rows
                .Select(t => new TicketFact(t.MachineId, t.Status, t.Priority, t.CreatedAt, t.ResolvedAt, t.LineStopDurationMinutes, t.AlarmCode, t.Id, t.Title, t.SlaDueAt))
                .ToList();
        }
        return (await _ticketRepository.GetAllAsync()).Select(ToFact).ToList();
    }

    private async Task<List<ControllerFact>> LoadControllersAsync(CancellationToken cancellationToken)
    {
        if (_db != null)
        {
            if (_db.Database.IsRelational())
            {
                try
                {
                    // PostgreSQL: only the two lifecycle fields leave the database, not the whole metadata document.
                    var slim = await _db.ClientPcs.AsNoTracking()
                        .Select(c => new
                        {
                            c.Id,
                            c.LastOnline,
                            MachineIds = c.ControlledMachines.Select(m => m.Id).ToList(),
                            State = c.SystemMetadata!.RootElement.GetProperty(AgentLifecycleIngestor.MetadataKey).GetProperty("State").GetString(),
                            At = c.SystemMetadata!.RootElement.GetProperty(AgentLifecycleIngestor.MetadataKey).GetProperty("LastEventAtUtc").GetString()
                        })
                        .ToListAsync(cancellationToken);
                    return slim.Select(c => new ControllerFact(c.Id, c.LastOnline, c.MachineIds, ControllerConnection.FromValues(c.State, c.At))).ToList();
                }
                catch (InvalidOperationException ex)
                {
                    _logger.LogWarning(ex, "Lifecycle state projection is not translatable; reading the metadata documents");
                }
            }
            var rows = await _db.ClientPcs.AsNoTracking()
                .Select(c => new { c.Id, c.LastOnline, MachineIds = c.ControlledMachines.Select(m => m.Id).ToList(), c.SystemMetadata })
                .ToListAsync(cancellationToken);
            return rows.Select(c => new ControllerFact(c.Id, c.LastOnline, c.MachineIds, ControllerConnection.FromSystemMetadata(c.SystemMetadata))).ToList();
        }
        return (await _controllerRepository.GetAllAsync())
            .Select(c => new ControllerFact(c.Id, c.LastOnline, (c.ControlledMachines ?? new List<Machine>()).Select(m => m.Id).ToList(),
                ControllerConnection.FromSystemMetadata(c.SystemMetadata)))
            .ToList();
    }

    /// <summary>Machine groups (plus membership rows when a DbContext is available) as a hierarchy resolver.</summary>
    private async Task<MachineHierarchyResolver> LoadHierarchyAsync(CancellationToken cancellationToken)
    {
        var groups = new List<MachineGroup>();
        var memberships = new List<(Guid GroupId, Guid MachineId)>();
        try
        {
            if (_groupRepository != null) groups = await _groupRepository.GetAllAsync(cancellationToken);
            if (_db != null)
            {
                var rows = await _db.MachineGroupMemberships.AsNoTracking()
                    .Select(m => new { m.GroupId, m.MachineId })
                    .ToListAsync(cancellationToken);
                memberships = rows.Select(m => (m.GroupId, m.MachineId)).ToList();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load machine groups for analytics");
        }
        return new MachineHierarchyResolver(groups, memberships);
    }

    /// <summary>Display names of the given organizations; empty without a DbContext.</summary>
    private async Task<Dictionary<string, string>> LoadOrganizationNamesAsync(IEnumerable<string?> organizationIds, CancellationToken cancellationToken)
    {
        var ids = organizationIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id!).Distinct().ToList();
        if (_db == null || ids.Count == 0) return new();
        try
        {
            var rows = await _db.AuthOrganizations.AsNoTracking()
                .Where(o => ids.Contains(o.Id))
                .Select(o => new { o.Id, o.Name })
                .ToListAsync(cancellationToken);
            return rows.Where(o => !string.IsNullOrWhiteSpace(o.Name)).ToDictionary(o => o.Id, o => o.Name);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to load organization names for analytics");
            return new();
        }
    }

    private async Task<StationTelemetrySnapshot?> GetSnapshotAsync(Guid machineId)
    {
        try
        {
            return await _cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machineId));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read station telemetry snapshot for {Machine}", machineId);
            return null;
        }
    }

    // ------------------------------------------------------------------ shared figures

    private static string MachineLabel(Machine m) =>
        m.DisplayName ?? (string.IsNullOrWhiteSpace(m.CustomIdentifier) ? m.Name : m.CustomIdentifier);

    private static bool IsDecommissioned(Machine m) =>
        string.Equals(m.Status, "decommissioned", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(m.Status, "dismantled", StringComparison.OrdinalIgnoreCase);

    /// <summary>Requested window clamped to [1 day, <see cref="MaxIncidentWindow"/>]; the default when omitted.</summary>
    public static TimeSpan NormalizeWindow(TimeSpan? window)
    {
        if (window is not { } w || w <= TimeSpan.Zero) return IncidentWindow;
        if (w < TimeSpan.FromDays(1)) return TimeSpan.FromDays(1);
        return w > MaxIncidentWindow ? MaxIncidentWindow : w;
    }

    /// <summary>Mean resolution time (minutes) of resolved tickets, null when none were resolved.</summary>
    private static double? MttrMinutes(IEnumerable<TicketFact> tickets)
    {
        var durations = ResolutionMinutes(tickets);
        return durations.Count > 0 ? Math.Round(durations.Average(), 1) : null;
    }

    private static List<double> ResolutionMinutes(IEnumerable<TicketFact> tickets) =>
        tickets
            .Where(t => t.ResolvedAt.HasValue && t.ResolvedAt.Value >= t.CreatedAt)
            .Select(t => (t.ResolvedAt!.Value - t.CreatedAt).TotalMinutes)
            .ToList();

    /// <summary>
    /// Repeat-incident interval per machine (hours): mean gap between consecutive incidents on the
    /// same machine, for machines with at least two incidents.
    /// </summary>
    private static List<double> RepeatIncidentGapsHours(IEnumerable<TicketFact> tickets) =>
        tickets
            .Where(t => t.MachineId.HasValue)
            .GroupBy(t => t.MachineId!.Value)
            .Select(g => g.Select(t => t.CreatedAt).OrderBy(d => d).ToList())
            .Where(times => times.Count >= 2)
            .Select(times => (times[^1] - times[0]).TotalHours / (times.Count - 1))
            .ToList();

    private static double? MtbfHours(IEnumerable<TicketFact> tickets)
    {
        var gaps = RepeatIncidentGapsHours(tickets);
        return gaps.Count > 0 ? Math.Round(gaps.Average(), 1) : null;
    }

    private static double? MeanOrNull(IEnumerable<double?> values)
    {
        var list = values.Where(v => v.HasValue).Select(v => v!.Value).ToList();
        return list.Count > 0 ? Math.Round(list.Average(), 1) : null;
    }

    private static double? DowntimeMinutes(IEnumerable<TicketFact> tickets)
    {
        var reported = tickets.Where(t => t.LineStopDurationMinutes.HasValue).Select(t => t.LineStopDurationMinutes!.Value).ToList();
        return reported.Count > 0 ? Math.Round(reported.Sum(), 1) : null;
    }

    /// <summary>
    /// Live state of a station from its snapshot alone with a fixed threshold: the PLC reported state
    /// while telemetry is fresh, UNKNOWN when fresh telemetry carries no state, STALE once the last
    /// sample is older than <paramref name="staleAfter"/>, NO_DATA when the station never reported.
    /// The fleet list uses <see cref="StationFreshnessPolicy.Evaluate"/> (arrivals, per-station
    /// thresholds, OFFLINE).
    /// </summary>
    public static string LiveState(StationTelemetrySnapshot? snapshot, DateTimeOffset now, TimeSpan staleAfter) =>
        StationFreshnessPolicy.Evaluate(snapshot, null, Array.Empty<ControllerConnection>(), now,
            new StationFreshnessOptions { FixedThreshold = staleAfter > TimeSpan.Zero ? staleAfter : DefaultTelemetryStaleAfter }).LiveState;

    /// <summary>Latest data time of a station: its snapshot or, if newer, the last block this instance received.</summary>
    private async Task<DateTimeOffset?> LastDataAtAsync(Guid machineId, StationTelemetrySnapshot? snapshot, CancellationToken cancellationToken) =>
        StationFreshnessPolicy.Latest(snapshot?.LastTelemetryAt, (await ArrivalsAsync(machineId, cancellationToken))?.LastArrivalAt);

    /// <summary>A station's arrivals across instances (shared view), else this instance's.</summary>
    private async Task<StationArrivals?> ArrivalsAsync(Guid machineId, CancellationToken cancellationToken) =>
        _freshnessView != null ? await _freshnessView.GetAsync(machineId, cancellationToken) : _freshness.Get(machineId);
}
