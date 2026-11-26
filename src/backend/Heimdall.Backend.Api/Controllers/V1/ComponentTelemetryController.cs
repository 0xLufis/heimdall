namespace Heimdall.Backend.Api.Controllers.V1;

using System.Text.Json;
using System.Text.RegularExpressions;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Machine;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Per-component live telemetry. Station telemetry is station-level; this maps station metrics to components of the
/// station's tree (and through their CAD reference to 3D nodes) and serves each component's latest values.
/// </summary>
[ApiController]
[Route("api/v1/machine/{stationId:guid}/component-telemetry")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public partial class ComponentTelemetryController : ControllerBase
{
    /// <summary>Most bindings one station may hold.</summary>
    public const int MaxBindingsPerStation = 500;

    private readonly AppDbContext _db;
    private readonly ILuaPlantDataProvider? _telemetry;

    public ComponentTelemetryController(AppDbContext db, ILuaPlantDataProvider? telemetry = null)
    {
        _db = db;
        _telemetry = telemetry;
    }

    [GeneratedRegex("^[a-z0-9._~-]{1,64}$", RegexOptions.IgnoreCase)]
    private static partial Regex MetricPattern();

    private Task<bool> StationExistsAsync(Guid stationId, CancellationToken ct) => _db.Machines.AnyAsync(m => m.Id == stationId, ct);

    /// <summary>Components with bindings and their latest values (live buffer, else the latest persisted minute).</summary>
    [HttpGet]
    public async Task<ActionResult<StationComponentTelemetryDto>> Get(Guid stationId, CancellationToken cancellationToken)
    {
        if (!await StationExistsAsync(stationId, cancellationToken)) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        var bindings = await _db.ComponentTelemetryBindings.AsNoTracking().Where(b => b.MachineId == stationId).ToListAsync(cancellationToken);
        var componentIds = bindings.Select(b => b.ComponentId).Distinct().ToList();
        var components = await _db.MachineComponents.AsNoTracking().Where(c => componentIds.Contains(c.Id)).ToListAsync(cancellationToken);
        var metrics = bindings.Select(b => b.Metric).Distinct().ToList();

        // Persisted fallback: the latest minute of each bound metric.
        var history = (await _db.StationTelemetryMinutes.AsNoTracking()
                .Where(m => m.MachineId == stationId && metrics.Contains(m.Metric))
                .GroupBy(m => m.Metric)
                .Select(g => g.OrderByDescending(m => m.BucketStart).First())
                .ToListAsync(cancellationToken))
            .ToDictionary(m => m.Metric);

        var result = new StationComponentTelemetryDto { StationId = stationId };
        foreach (var component in components.OrderBy(c => c.FunctionalSlotIdentifier).ThenBy(c => c.Name))
        {
            var cad = ParseCad(component.EplanCadRefJson);
            var dto = new ComponentTelemetryDto
            {
                ComponentId = component.Id,
                ComponentName = component.Name,
                FunctionalSlotIdentifier = component.FunctionalSlotIdentifier,
                CadHandle = cad?.CadHandle,
                DeviceTag = cad?.DeviceTag
            };
            foreach (var binding in bindings.Where(b => b.ComponentId == component.Id).OrderBy(b => b.Metric))
            {
                var value = new ComponentLiveValueDto { Metric = binding.Metric, Label = binding.Label, Unit = binding.Unit };
                var live = _telemetry == null ? null : await _telemetry.GetTelemetryHistoryAsync(stationId.ToString(), binding.Metric, 1, cancellationToken);
                if (live is { Count: > 0 })
                {
                    (value.Value, value.Timestamp, value.Source) = (live[^1].Value, live[^1].Timestamp, "live");
                }
                else if (history.TryGetValue(binding.Metric, out var minute))
                {
                    (value.Value, value.Timestamp, value.Source) = (minute.Last, minute.LastAt, "history");
                }
                dto.Values.Add(value);
            }
            result.Components.Add(dto);
        }
        return Ok(result);
    }

    /// <summary>The station's bindings (without values).</summary>
    [HttpGet("bindings")]
    public async Task<ActionResult<List<ComponentTelemetryBindingDto>>> GetBindings(Guid stationId, CancellationToken cancellationToken)
    {
        if (!await StationExistsAsync(stationId, cancellationToken)) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        return Ok(await _db.ComponentTelemetryBindings.AsNoTracking().Where(b => b.MachineId == stationId)
            .OrderBy(b => b.ComponentId).ThenBy(b => b.Metric)
            .Select(b => new ComponentTelemetryBindingDto { ComponentId = b.ComponentId, Metric = b.Metric, Label = b.Label, Unit = b.Unit })
            .ToListAsync(cancellationToken));
    }

    /// <summary>
    /// Replaces every binding of the station. Components must belong to the station. 403 for a tenant and a station
    /// without an organisation (only the platform scope changes shared stations).
    /// </summary>
    [HttpPut("bindings")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<List<ComponentTelemetryBindingDto>>> PutBindings(Guid stationId, [FromBody] ComponentTelemetryBindingsRequest request,
        CancellationToken cancellationToken)
    {
        var station = await _db.Machines.AsNoTracking().Where(m => m.Id == stationId).Select(m => new { m.Id, m.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
        if (station == null) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        // A station without an organisation is read-only for tenants (403), like every other station write.
        TenantWriteScope.EnsureMayChange(_db, station.OrganizationId);
        var bindings = request?.Bindings ?? new List<ComponentTelemetryBindingDto>();
        if (bindings.Count > MaxBindingsPerStation)
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"At most {MaxBindingsPerStation} bindings per station."));

        var stationComponents = (await _db.MachineComponents.AsNoTracking().Where(c => c.MachineId == stationId).Select(c => c.Id).ToListAsync(cancellationToken)).ToHashSet();
        foreach (var binding in bindings)
        {
            binding.Metric = binding.Metric?.Trim() ?? string.Empty;
            if (!MetricPattern().IsMatch(binding.Metric))
                return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Metric '{binding.Metric}' must be 1-64 characters of letters, digits, '.', '_', '-', '~'."));
            if (!stationComponents.Contains(binding.ComponentId))
                return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Component {binding.ComponentId} is not part of this station."));
        }
        var distinct = bindings.GroupBy(b => (b.ComponentId, b.Metric)).Select(g => g.Last()).ToList();

        _db.ComponentTelemetryBindings.RemoveRange(await _db.ComponentTelemetryBindings.Where(b => b.MachineId == stationId).ToListAsync(cancellationToken));
        var now = DateTimeOffset.UtcNow;
        _db.ComponentTelemetryBindings.AddRange(distinct.Select(b => new ComponentTelemetryBinding
        {
            MachineId = stationId,
            ComponentId = b.ComponentId,
            Metric = b.Metric,
            Label = string.IsNullOrWhiteSpace(b.Label) ? null : b.Label.Trim()[..Math.Min(b.Label.Trim().Length, 128)],
            Unit = string.IsNullOrWhiteSpace(b.Unit) ? null : b.Unit.Trim()[..Math.Min(b.Unit.Trim().Length, 32)],
            OrganizationId = station.OrganizationId,
            UpdatedAt = now
        }));
        await _db.SaveChangesAsync(cancellationToken);
        return await GetBindings(stationId, cancellationToken);
    }

    private static EplanCadReference? ParseCad(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<EplanCadReference>(json); }
        catch (JsonException) { return null; }
    }
}
