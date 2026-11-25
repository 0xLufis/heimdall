namespace Heimdall.Backend.Api.Dtos;

/// <summary>
/// Fleet maintenance summary (GET /api/v1/analytics/fleet-summary). Every figure is computed from
/// stored tickets, stock items and client PCs for the requested look-back window; a figure
/// without data is null and its sample size is reported next to it.
/// </summary>
public class FleetSummaryDto
{
    public DateTimeOffset GeneratedAt { get; set; }
    /// <summary>Look-back window (days) of the ticket based figures.</summary>
    public int WindowDays { get; set; }
    /// <summary>Number of (tenant-visible) machines.</summary>
    public int TotalMachines { get; set; }

    /// <summary>Client PCs (station controllers) visible to the caller.</summary>
    public int ControllerCount { get; set; }
    /// <summary>Controllers whose agent reported within <see cref="ControllerOnlineWindowSeconds"/>.</summary>
    public int ControllersOnline { get; set; }
    /// <summary>ControllersOnline / ControllerCount in percent; null without controllers. This is agent connectivity, not production availability.</summary>
    public double? ControllerOnlinePercentage { get; set; }
    public int ControllerOnlineWindowSeconds { get; set; }

    /// <summary>Tickets created inside the window (all statuses, with or without a machine).</summary>
    public int IncidentCount { get; set; }
    /// <summary>Tickets created inside the window that are resolved; the sample of <see cref="AverageMttrMinutes"/>.</summary>
    public int ResolvedIncidentCount { get; set; }
    /// <summary>Mean time from ticket creation to resolution (minutes) for tickets created inside the window; null without resolved tickets.</summary>
    public double? AverageMttrMinutes { get; set; }
    /// <summary>
    /// Mean gap (hours) between consecutive tickets on the same machine, averaged over the machines
    /// with at least two tickets in the window. It is a repeat-incident interval, not a runtime based
    /// MTBF (no machine runtime counters are ingested); null without such machines.
    /// </summary>
    public double? AverageMtbfHours { get; set; }
    /// <summary>Machines with at least two tickets in the window; the sample of <see cref="AverageMtbfHours"/>.</summary>
    public int MtbfMachineCount { get; set; }

    /// <summary>SLA resolution target of Critical tickets in hours (<c>TicketSlaPolicy</c>).</summary>
    public double CriticalSlaHours { get; set; }
    /// <summary>Tickets created inside the window that carry an SLA due date; the sample of <see cref="SlaCompliancePercentage"/>.</summary>
    public int SlaTicketCount { get; set; }
    /// <summary>Of those, the tickets resolved after their due date or still open past it.</summary>
    public int SlaBreachedCount { get; set; }
    /// <summary>(SlaTicketCount - SlaBreachedCount) / SlaTicketCount in percent; null without such tickets.</summary>
    public double? SlaCompliancePercentage { get; set; }
    /// <summary>Open tickets that are breached or at risk (any age), soonest due first, capped.</summary>
    public List<SlaWarningDto> SlaWarnings { get; set; } = new();
    /// <summary>Total number of SLA warnings.</summary>
    public int SlaWarningTotal { get; set; }
    public List<TopFaultingMachineDto> TopFaultingMachines { get; set; } = new();
    public BacklogAgeDto MaintenanceBacklog { get; set; } = new();
    /// <summary>Stock items at or below their minimum threshold (worst first, capped).</summary>
    public List<StockDepletionItemDto> StockDepletion { get; set; } = new();
    /// <summary>Total number of stock items at or below their minimum threshold.</summary>
    public int StockDepletionTotal { get; set; }
}

public class TopFaultingMachineDto
{
    public string MachineId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>Custom identifier, else machine name: what the machine directory can be searched by.</summary>
    public string Identifier { get; set; } = string.Empty;
    /// <summary>Line (machine group name, else the legacy line text); empty when unassigned.</summary>
    public string Line { get; set; } = string.Empty;
    /// <summary>Tickets created for the machine inside the window.</summary>
    public int IncidentCount { get; set; }
    /// <summary>Of those, the tickets that are still open.</summary>
    public int OpenTicketCount { get; set; }
    /// <summary>Sum of reported line-stop durations; null when no ticket reported one.</summary>
    public double? TotalDowntimeMinutes { get; set; }
    /// <summary>Most frequent alarm code on the machine's tickets; empty when none carried one.</summary>
    public string PrimaryAlarmCode { get; set; } = string.Empty;
}

/// <summary>An open ticket past its SLA due date (<c>Breached</c>) or in the last quarter of its window (<c>AtRisk</c>).</summary>
public class SlaWarningDto
{
    public Guid TicketId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Priority { get; set; } = string.Empty;
    public Guid? MachineId { get; set; }
    public string? MachineName { get; set; }
    public DateTimeOffset SlaDueAt { get; set; }
    /// <summary>Minutes until the due date; negative once breached.</summary>
    public double MinutesRemaining { get; set; }
    /// <summary>Breached | AtRisk.</summary>
    public string State { get; set; } = string.Empty;
}

public class BacklogAgeDto
{
    public int Under24Hours { get; set; }
    public int OneToThreeDays { get; set; }
    public int OverThreeDays { get; set; }
    /// <summary>Open tickets past their SLA due date (legacy tickets without one: Critical and older than CriticalSlaHours).</summary>
    public int CriticalBreached { get; set; }
}

public class StockDepletionItemDto
{
    public string PartNumber { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public int CurrentStock { get; set; }
    public int MinStockThreshold { get; set; }
    /// <summary>"Critical" when out of stock, else "Warning".</summary>
    public string Criticality { get; set; } = "Warning";
}

public class MachineTrendSeriesDto
{
    public string MachineId { get; set; } = string.Empty;
    /// <summary>History key the request resolved to (e.g. "vibration_mms"); empty when the metric has no history source.</summary>
    public string MetricKey { get; set; } = string.Empty;
    public string MetricName { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    /// <summary>Target the station itself reports for the metric (cycle time, parts per hour); null when it reports none.</summary>
    public double? NominalValue { get; set; }
    /// <summary>No tolerance source exists on the backend; always null.</summary>
    public double? UpperTolerance { get; set; }
    /// <summary>No tolerance source exists on the backend; always null.</summary>
    public double? LowerTolerance { get; set; }
    public List<TelemetryPointDto> Points { get; set; } = new();
    public List<AnomalyDetailDto> DetectedAnomalies { get; set; } = new();
    /// <summary>Regression / moving average over <see cref="Points"/>; null without points.</summary>
    public RollingTrendsDto? StatisticalTrends { get; set; }
    public RecipeForecastDto? RecipeForecast { get; set; }
    public List<RecipeItemDto> AvailableRecipes { get; set; } = new();
    /// <summary>Samples the in-memory history keeps per station metric (older samples are dropped).</summary>
    public int BufferCapacity { get; set; }
    /// <summary>Samples currently buffered for this station metric, before the time-range filter.</summary>
    public int BufferedSampleCount { get; set; }
    public DateTime? BufferedFrom { get; set; }
    public DateTime? BufferedTo { get; set; }
    /// <summary>Station metrics that currently have buffered history for this machine.</summary>
    public List<TrendMetricOptionDto> AvailableMetrics { get; set; } = new();
    /// <summary>
    /// <c>history</c>: persisted per-minute aggregates (points are minute averages, the counts are
    /// minutes, <see cref="BufferCapacity"/> is the longest series); <c>buffer</c>: the in-process Lua
    /// sample buffer (only without the history store).
    /// </summary>
    public string Source { get; set; } = "buffer";
    /// <summary>
    /// Spacing of the points in seconds: 60 for per-minute history, the bucket size (300, 900, 3600, ...) when a
    /// long window was bucketed (<see cref="Aggregation"/> is <c>bucket</c>); null for raw buffered samples.
    /// </summary>
    public int? ResolutionSeconds { get; set; }
    /// <summary>
    /// What one point is: <c>minute</c> (a minute average with its min / max), <c>bucket</c> (the mean, lowest and
    /// highest value of <see cref="ResolutionSeconds"/> seconds, aligned to UTC) or <c>raw</c> (a buffered sample).
    /// </summary>
    public string Aggregation { get; set; } = "raw";
    /// <summary>The <c>resolution</c> the request asked for: <c>auto</c> (bucket long windows), <c>minute</c>, <c>5m</c>, <c>15m</c>, <c>1h</c>, <c>6h</c>, <c>1d</c>.</summary>
    public string RequestedResolution { get; set; } = "auto";
    /// <summary>Measurements in the window before bucketing (minutes for history); the statistics are computed over these.</summary>
    public int MeasurementCount { get; set; }
    /// <summary>
    /// True for metrics whose value 0 means "no measurement" (cycle time while the station is stopped): those
    /// minutes are left out of <see cref="Points"/>, of the statistics and of the outliers, and listed in <see cref="Gaps"/>.
    /// </summary>
    public bool ZeroMeansNoMeasurement { get; set; }
    /// <summary>Stored minutes (or samples) left out because their value 0 means no measurement.</summary>
    public int ExcludedPointCount { get; set; }
    /// <summary>
    /// Stretches without a measurement inside the series, oldest first: <c>stopped</c> (value 0 where 0 means no
    /// measurement) and <c>noData</c> (nothing stored for at least three times the resolution). At most 200 are listed.
    /// </summary>
    public List<TrendGapDto> Gaps { get; set; } = new();
    /// <summary>Number of gaps found (<see cref="Gaps"/> may list fewer).</summary>
    public int GapCount { get; set; }
    /// <summary>Outliers found (<see cref="DetectedAnomalies"/> lists the 200 most extreme).</summary>
    public int DetectedAnomalyCount { get; set; }
    /// <summary>How outliers were found; null without points.</summary>
    public OutlierDetectionDto? OutlierDetection { get; set; }
}

/// <summary>A stretch of a trend series without a measurement.</summary>
public class TrendGapDto
{
    /// <summary>First instant without a measurement.</summary>
    public DateTime From { get; set; }
    /// <summary>First instant with a measurement again (exclusive end).</summary>
    public DateTime To { get; set; }
    public double Minutes { get; set; }
    /// <summary><c>stopped</c> or <c>noData</c>.</summary>
    public string Reason { get; set; } = "noData";
}

/// <summary>The outlier method of a trend series, so a client can explain a flagged point.</summary>
public class OutlierDetectionDto
{
    /// <summary><c>hampel</c>: distance from the rolling median in robust standard deviations (1.4826 x MAD).</summary>
    public string Method { get; set; } = "hampel";
    /// <summary>Measurements on each side that form a point's reference.</summary>
    public int HalfWindowPoints { get; set; }
    /// <summary>Neighbours further away than this many minutes are not part of the reference.</summary>
    public double MaxNeighbourMinutes { get; set; }
    public double WarningThreshold { get; set; }
    public double CriticalThreshold { get; set; }
}

public class TrendMetricOptionDto
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Unit { get; set; } = string.Empty;
    public int SampleCount { get; set; }
    /// <summary>True when the value 0 of this metric means "no measurement" (see <see cref="MachineTrendSeriesDto.ZeroMeansNoMeasurement"/>).</summary>
    public bool ZeroMeansNoMeasurement { get; set; }
}

public class RollingTrendsDto
{
    /// <summary>
    /// Change per point spacing (<see cref="SlopePerHour"/> x the resolution), kept for clients that draw
    /// <c>intercept + slope * index</c>. It is exact only where no point is missing: prefer <see cref="SlopePerHour"/>.
    /// </summary>
    public double LinearRegressionSlope { get; set; }
    /// <summary>The fitted value at <see cref="InterceptAt"/> (the first point).</summary>
    public double LinearRegressionIntercept { get; set; }
    /// <summary>Share of the variance the line explains, of the fit against time.</summary>
    public double R2Score { get; set; }
    /// <summary>Slope of the least-squares line fitted against time: change of the value per hour.</summary>
    public double SlopePerHour { get; set; }
    /// <summary>Unit of <see cref="SlopePerHour"/>, e.g. <c>s/h</c>.</summary>
    public string SlopeUnit { get; set; } = "/h";
    /// <summary>The instant <see cref="LinearRegressionIntercept"/> is the fitted value of.</summary>
    public DateTime? InterceptAt { get; set; }
    /// <summary>Hours from the first to the last measurement.</summary>
    public double WindowHours { get; set; }
    /// <summary>Change of the fitted line from the first to the last measurement (<see cref="SlopePerHour"/> x <see cref="WindowHours"/>).</summary>
    public double ChangeOverWindow { get; set; }
    /// <summary>Robust standard deviation of the measurements (1.4826 x the median absolute deviation).</summary>
    public double RobustSigma { get; set; }
    public int MovingAverageWindow { get; set; } = 5;
    public List<double> MovingAverages { get; set; } = new();
    public List<double> UpperStdDevCorridor { get; set; } = new();
    public List<double> LowerStdDevCorridor { get; set; } = new();
    /// <summary>
    /// <c>DriftingUp</c> / <c>DriftingDown</c>: the fitted line changes by at least 5 % of the series' level over
    /// the window and explains at least 10 % of the variance; otherwise <c>Volatile</c> when the robust sigma
    /// exceeds 12 % of the level, else <c>Stable</c>.
    /// </summary>
    public string TrendDirection { get; set; } = "Stable"; // "Stable" | "DriftingUp" | "DriftingDown" | "Volatile"
}

public class RecipeForecastDto
{
    public string RecipeId { get; set; } = string.Empty;
    public string RecipeName { get; set; } = string.Empty;
    public double TargetBaseline { get; set; }
    public double UpperTolerance { get; set; }
    public double LowerTolerance { get; set; }
    public double DriftPercentage { get; set; }
    public int ForecastCyclesUntilFailure { get; set; }
    public string ToolWearStatus { get; set; } = "Nominal"; // "Nominal" | "Warning" | "CriticalImpendingFailure"
    public string RecommendedAction { get; set; } = string.Empty;
}

public class RecipeItemDto
{
    public string RecipeId { get; set; } = string.Empty;
    public string RecipeName { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
}

public class TelemetryPointDto
{
    public DateTime Timestamp { get; set; }
    /// <summary>The minute average, the bucket mean or the raw sample.</summary>
    public double Value { get; set; }
    /// <summary>True when the point (or a measurement inside its bucket) is an outlier.</summary>
    public bool IsAnomaly { get; set; }
    /// <summary>Robust score of the point's most extreme measurement: distance from the rolling median in robust standard deviations; 0 when not judged.</summary>
    public double ZScore { get; set; }
    /// <summary>Lowest value inside the minute / bucket; null for raw samples.</summary>
    public double? Min { get; set; }
    /// <summary>Highest value inside the minute / bucket; null for raw samples.</summary>
    public double? Max { get; set; }
    /// <summary>Measurements (minutes) inside a bucket; null for minute averages and raw samples.</summary>
    public int? Count { get; set; }
}

public class AnomalyDetailDto
{
    public DateTime Timestamp { get; set; }
    public string Metric { get; set; } = string.Empty;
    public double Value { get; set; }
    public double ExpectedValue { get; set; }
    public double ZScore { get; set; }
    public string Severity { get; set; } = "Warning";
    public string Description { get; set; } = string.Empty;
}

public class LineKpiDto
{
    /// <summary>Line machine-group id.</summary>
    public string LineId { get; set; } = string.Empty;
    public string LineName { get; set; } = string.Empty;
    /// <summary>Mean over the line's stations reporting telemetry; null when none do.</summary>
    public double? Oee { get; set; }
    public double? Availability { get; set; }
    public double? Performance { get; set; }
    public double? Quality { get; set; }
    public double? MtbfHours { get; set; }
    public double? MttrMinutes { get; set; }
    public int IncidentCount { get; set; }
}

/// <summary>
/// Station overlay for the plant map (GET /api/v1/analytics/station-kpis). Production values are
/// null until the station's PLC reports them; ticket fields come from stored maintenance tickets.
/// Mirrored by <c>StationTelemetryKpi</c> in <c>app/composables/useStationTelemetry.ts</c>.
/// </summary>
public class StationKpiDto
{
    /// <summary>Machine id.</summary>
    public string StationId { get; set; } = string.Empty;
    /// <summary>Floor-plan handle, else custom identifier, else name.</summary>
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? LineId { get; set; }
    public string? LineName { get; set; }
    public double? Oee { get; set; }
    public double? Availability { get; set; }
    public double? Performance { get; set; }
    public double? Quality { get; set; }
    public double? Yield { get; set; }
    public double? PartsPerHour { get; set; }
    public double? TargetPartsPerHour { get; set; }
    public double? CycleTimeSeconds { get; set; }
    public double? TargetCycleTimeSeconds { get; set; }
    public long? TotalPartsProduced { get; set; }
    public long? ScrapParts { get; set; }
    // Last reported machine dynamics (same values as StationOscillationBroadcastDto); null until reported.
    public double? VibrationMmS { get; set; }
    public double? SpindleRpm { get; set; }
    public double? CycleTimeMs { get; set; }
    public double? PowerKw { get; set; }
    public double? TemperatureC { get; set; }
    public double? FrequencyHz { get; set; }
    /// <summary>RUNNING | IDLE | WARNING | FAULTED | MAINTENANCE | UNKNOWN (no telemetry).</summary>
    public string OperationalStatus { get; set; } = "UNKNOWN";
    public int ActiveTicketCount { get; set; }
    public int CriticalTicketCount { get; set; }
    /// <summary>An open ticket of the station is past its SLA due date.</summary>
    public bool HasSlaBreach { get; set; }
    public DateTimeOffset? LastTelemetryAt { get; set; }
}

/// <summary>
/// Fleet analytics station list (GET /api/v1/analytics/fleet-stations): one row per tenant-visible
/// machine with the dimensions it can be grouped and filtered by.
/// </summary>
public class FleetStationsDto
{
    public DateTimeOffset GeneratedAt { get; set; }
    /// <summary>Look-back window (days) of the per-station ticket figures.</summary>
    public int WindowDays { get; set; }
    public DateTimeOffset WindowStart { get; set; }
    /// <summary>
    /// The fixed stale threshold when <c>Analytics:TelemetryStaleSeconds</c> is set; otherwise the
    /// threshold of stations whose sample interval is not learned yet. Each station's own threshold
    /// is <see cref="FleetStationDto.StaleAfterSeconds"/>.
    /// </summary>
    public int TelemetryStaleAfterSeconds { get; set; }
    /// <summary>Per-station thresholds: a station is STALE after this many missed samples; null with a fixed threshold.</summary>
    public int? StaleAfterMissedSamples { get; set; }
    /// <summary>Lower / upper clamp of the per-station threshold (seconds); null with a fixed threshold.</summary>
    public double? StaleFloorSeconds { get; set; }
    public double? StaleCeilingSeconds { get; set; }
    /// <summary>A controller whose agent reported within this window counts as online.</summary>
    public int ControllerOnlineWindowSeconds { get; set; }
    /// <summary>SLA resolution target of Critical tickets in hours (<c>TicketSlaPolicy</c>).</summary>
    public double CriticalSlaHours { get; set; }
    public List<FleetStationDto> Stations { get; set; } = new();
}

/// <summary>
/// One station of the fleet analytics list: the <see cref="StationKpiDto"/> overlay (latest
/// telemetry snapshot + open tickets) extended with grouping dimensions, ticket figures for the
/// requested window and controller connectivity. Values without a data source are null.
/// </summary>
public class FleetStationDto : StationKpiDto
{
    /// <summary>Operating hours counter the PLC reports (<c>machine_hours</c>); null when it reports none.</summary>
    public double? TotalMachineHours { get; set; }
    /// <summary>How far that counter advanced inside the window (telemetry history); null without two readings.</summary>
    public double? RuntimeHoursInWindow { get; set; }
    /// <summary>Runtime-based MTBF: <see cref="RuntimeHoursInWindow"/> per incident in the window; null without incidents or runtime data.</summary>
    public double? RuntimeMtbfHours { get; set; }

    /// <summary>The machine's own name (unique registry name).</summary>
    public string MachineName { get; set; } = string.Empty;
    public string? CustomIdentifier { get; set; }
    public string? PinnedObjectHandle { get; set; }
    public string? OrganizationId { get; set; }
    /// <summary>Organization display name; null when the machine has no organization or its name is unknown.</summary>
    public string? OrganizationName { get; set; }
    public string? MachineType { get; set; }
    /// <summary>Lifecycle status of the machine record: active | inactive | maintenance | decommissioned | dismantled.</summary>
    public string LifecycleStatus { get; set; } = "active";
    public string? CellType { get; set; }
    public string? ParentStationId { get; set; }

    // Hierarchy above / below the line (the line itself is StationKpiDto.LineId / LineName).
    public string? SubLineId { get; set; }
    public string? SubLineName { get; set; }
    public string? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public string? BusinessUnitId { get; set; }
    public string? BusinessUnitName { get; set; }

    /// <summary>
    /// RUNNING | IDLE | WARNING | FAULTED | MAINTENANCE (state reported by the PLC, telemetry fresh),
    /// UNKNOWN (telemetry fresh, no state reported), STALE (last telemetry older than
    /// <see cref="StaleAfterSeconds"/>), OFFLINE (every bound controller's agent disconnected — MQTT
    /// last will or graceful stop — and no data arrived since), NO_DATA (never reported telemetry).
    /// </summary>
    public string LiveState { get; set; } = "NO_DATA";
    /// <summary>Age of the last telemetry at <see cref="FleetStationsDto.GeneratedAt"/>; null when never reported.</summary>
    public double? TelemetryAgeSeconds { get; set; }
    /// <summary>This station's stale threshold: missed samples × learned interval, clamped; or the fixed / fallback threshold.</summary>
    public double StaleAfterSeconds { get; set; }
    /// <summary>Learned sample interval (median gap between PLC blocks seen by this backend instance); null until learned.</summary>
    public double? SampleIntervalSeconds { get; set; }

    /// <summary>Tickets created for the station inside the window (all statuses).</summary>
    public int IncidentCount { get; set; }
    /// <summary>Of those, the resolved ones; the sample of <see cref="MttrMinutes"/>.</summary>
    public int ResolvedIncidentCount { get; set; }
    /// <summary>Mean creation-to-resolution time (minutes) of the window's resolved tickets; null without any.</summary>
    public double? MttrMinutes { get; set; }
    /// <summary>Sum of the line-stop durations reported on the window's tickets; null when none reported one.</summary>
    public double? DowntimeMinutes { get; set; }
    public DateTimeOffset? LastIncidentAt { get; set; }
    /// <summary>Creation time of the oldest still open ticket; null without open tickets.</summary>
    public DateTimeOffset? OldestOpenTicketAt { get; set; }

    /// <summary>Client PCs bound to the station.</summary>
    public int ControllerCount { get; set; }
    /// <summary>Bound client PCs whose agent reported within the online window.</summary>
    public int ControllersOnline { get; set; }
    public DateTimeOffset? ControllerLastSeenAt { get; set; }
}
