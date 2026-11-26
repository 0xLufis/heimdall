using Heimdall.Infrastructure.Repositories;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Controller for managing Machine (Station) entities using repository interfaces.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class MachineController : ControllerBase
{
    private readonly IStationRepository _stationRepository;
    private readonly AppDbContext? _context;
    private readonly IGenericTemplateService? _templateService;
    private readonly IAuthorizationService? _authorizationService;

    public MachineController(
        IStationRepository stationRepository,
        AppDbContext? context = null,
        IGenericTemplateService? templateService = null,
        IAuthorizationService? authorizationService = null)
    {
        _stationRepository = stationRepository;
        _context = context;
        _templateService = templateService;
        _authorizationService = authorizationService;
    }

    /// <summary>Resolves a machine id from its custom identifier or name without loading the whole fleet.</summary>
    private async Task<Guid?> FindMachineIdByIdentifierAsync(string id)
    {
        if (_context != null)
        {
            return await _context.Machines.AsNoTracking()
                .Where(m => m.CustomIdentifier == id || m.Name == id)
                .Select(m => (Guid?)m.Id)
                .FirstOrDefaultAsync();
        }
        var all = await _stationRepository.GetAllAsync();
        return all.FirstOrDefault(m => m.CustomIdentifier == id || m.Name == id)?.Id;
    }

    /// <summary>
    /// The caller's organization (Better-Auth active organization, exposed as the "OrgId" claim).
    /// Only platform administrators may act on behalf of a different organization, or without one (null: a station
    /// without an organisation); a caller without an organisation is refused otherwise (security review r9 B-12: this
    /// used to fall back to an invented organisation id "default").
    /// </summary>
    private async Task<(string? OrgId, bool Allowed)> ResolveTargetOrganizationAsync(string? requestedOrgId)
    {
        var callerOrg = User?.FindFirst(Heimdall.Backend.Api.Security.TenantScopeMiddleware.OrgClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(callerOrg)) callerOrg = null;
        var isPlatformAdmin = _authorizationService != null && User != null &&
            (await _authorizationService.AuthorizeAsync(User, AuthorizationPolicies.PlantWideAccess)).Succeeded;
        if (string.IsNullOrWhiteSpace(requestedOrgId) || string.Equals(requestedOrgId, callerOrg, StringComparison.Ordinal))
            return (callerOrg, callerOrg != null || isPlatformAdmin);

        return (requestedOrgId, isPlatformAdmin);
    }

    /// <summary>
    /// The people a station names belong to its organisation (security review r10 A3-3: the create body's ids were copied
    /// unchecked, so machine-raised tickets went to another organisation's user): the preferred technician is a dedication
    /// (<see cref="DedicationChecks.CheckAsync"/>: member, and the caller may dedicate them, 400 / 403), the SPOC and the
    /// owner must be members (400). A platform administrator's station without an organisation needs existing users only.
    /// Null when they may be stored; without a database every named person is refused (fail closed).
    /// </summary>
    private async Task<ActionResult?> CheckStationPeopleAsync(string? organizationId, string? preferredTechnicianId, string? spocUserId, string? ownerUserId)
    {
        if (string.IsNullOrWhiteSpace(preferredTechnicianId) && string.IsNullOrWhiteSpace(spocUserId) && string.IsNullOrWhiteSpace(ownerUserId)) return null;
        if (_context == null)
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "The people a station names cannot be checked."));
        var members = Heimdall.Backend.Api.Security.DedicationChecks.MemberOrganization(
            Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext), organizationId);
        if (members == Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel) members = organizationId;
        if (!string.IsNullOrWhiteSpace(preferredTechnicianId)
            && await Heimdall.Backend.Api.Security.DedicationChecks.CheckAsync(_context, User, "machine",
                   new[] { ("preferredTechnicianId", (string?)preferredTechnicianId) }, members) is { } refused)
        {
            return refused;
        }
        return await Heimdall.Backend.Api.Security.DedicationChecks.CheckMembersAsync(_context,
                   new[] { ("spocUserId", spocUserId), ("ownerUserId", ownerUserId) }, members);
    }

    /// <summary>The system-setting key of an organisation's machine type filter; the platform's own without one.</summary>
    private static string MachineTypesKey(string? organizationId) => $"OrgMachineTypes_{organizationId ?? "default"}";

    [HttpGet]
    public async Task<ActionResult<IEnumerable<Heimdall.Backend.Api.Dtos.MachineDto>>> GetMachines()
    {
        var machines = await _stationRepository.GetAllAsync();
        var dtos = machines.Select(m => new Heimdall.Backend.Api.Dtos.MachineDto
        {
            Id = m.Id,
            Name = m.Name,
            DisplayName = m.DisplayName,
            // Null for a station without an organisation (visible to every organisation): never an invented name.
            OrganizationId = m.OrganizationId,
            CustomIdentifier = m.CustomIdentifier,
            MachineType = m.MachineType,
            GroupId = m.GroupId,
            PreferredTechnicianId = m.PreferredTechnicianId,
            PreferredTechnicianName = m.PreferredTechnicianName,
            PinnedObjectHandle = m.PinnedObjectHandle,
            Status = m.Status ?? "active",
            DecommissionReason = m.DecommissionReason,
            DecommissionDate = m.DecommissionDate,
            DecommissionDisposition = m.DecommissionDisposition,
            Spoc = m.Spoc,
            SpocUserId = m.SpocUserId,
            Owner = m.Owner,
            OwnerUserId = m.OwnerUserId,
            SubLineGroupId = m.SubLineGroupId,
            SubLineGroupName = m.SubLineGroup?.Name,
            LineGroupId = m.LineGroupId,
            LineGroupName = m.LineGroup?.Name,
            ProjectGroupId = m.ProjectGroupId,
            ProjectGroupName = m.ProjectGroup?.Name,
            BusinessUnitGroupId = m.BusinessUnitGroupId,
            BusinessUnitGroupName = m.BusinessUnitGroup?.Name,
            ParentMachineId = m.ParentMachineId,
            ParentMachineName = m.ParentMachine?.Name,
            SubMachineIndex = m.SubMachineIndex,
            CellType = m.CellType,
            IsCellOrRoundtable = m.IsCellOrRoundtable,
            SubMachines = m.SubMachines.Select(Heimdall.Backend.Api.Dtos.SubMachineSummaryDto.From).ToList(),
            Controllers = m.Controllers.Select(c => new Heimdall.Backend.Api.Dtos.ClientPcSummaryDto
            {
                Id = c.Id,
                Hostname = c.Hostname,
                PinnedObjectHandle = c.PinnedObjectHandle,
                Name = c.Name
            }).ToList(),
            ResponsibleTeams = m.ResponsibleTeams.Select(t => new Heimdall.Backend.Api.Dtos.TeamSummaryDto
            {
                Id = t.Id,
                Name = t.Name
            }).ToList()
        }).ToList();

        return Ok(dtos);
    }

    [HttpGet("by-technology")]
    public async Task<IActionResult> GetMachinesByTechnology()
    {
        var machines = await _stationRepository.GetAllAsync();
        var grouped = machines
            .GroupBy(m => string.IsNullOrWhiteSpace(m.MachineType) ? "General Assembly" : m.MachineType)
            .Select(g => new
            {
                Technology = g.Key,
                MachineCount = g.Count(),
                Machines = g.Select(m => new
                {
                    m.Id,
                    m.Name,
                    m.DisplayName,
                    m.CustomIdentifier,
                    m.MachineType,
                    m.GroupId,
                    m.Spoc,
                    m.Owner,
                    SubMachinesCount = m.SubMachines.Count,
                    ControllersCount = m.Controllers.Count,
                    Controllers = m.Controllers.Select(c => new { c.Id, c.Hostname, c.IpAddress, c.LastOnline })
                }).ToList()
            })
            .OrderByDescending(g => g.MachineCount)
            .ToList();

        return Ok(grouped);
    }

    [HttpGet("by-line")]
    public async Task<IActionResult> GetMachinesByLine()
    {
        var machines = await _stationRepository.GetAllAsync();
        var grouped = machines
            .GroupBy(m => string.IsNullOrWhiteSpace(m.GroupId) ? (m.LineGroup?.Name ?? "Unassigned Line") : m.GroupId)
            .Select(g => new
            {
                LineId = g.Key,
                LineName = g.Key,
                MachineCount = g.Count(),
                ControllersCount = g.Sum(m => m.Controllers.Count),
                Machines = g.Select(m => new
                {
                    m.Id,
                    m.Name,
                    m.DisplayName,
                    m.CustomIdentifier,
                    m.MachineType,
                    m.GroupId,
                    m.Spoc,
                    m.Owner,
                    SubMachinesCount = m.SubMachines.Count,
                    Controllers = m.Controllers.Select(c => new { c.Id, c.Hostname, c.IpAddress, c.LastOnline })
                }).ToList()
            })
            .OrderBy(g => g.LineName)
            .ToList();

        return Ok(grouped);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<Machine>> GetMachine(string id)
    {
        Machine? machine = Guid.TryParse(id, out var g) ? await _stationRepository.GetByIdAsync(g) : null;
        if (machine == null)
        {
            var byIdentifier = await FindMachineIdByIdentifierAsync(id);
            if (byIdentifier.HasValue) machine = await _stationRepository.GetByIdAsync(byIdentifier.Value);
        }
        if (machine == null) return NotFound();
        return Ok(machine);
    }

    /// <summary>Longest page of service log entries.</summary>
    public const int MaxServiceLogPage = 500;

    /// <summary>
    /// The machine's service journal (<c>machine_service_logs</c>), newest first, optionally only
    /// entries before <paramref name="before"/> (paging). 404 when the machine is unknown or outside
    /// the caller's organization.
    /// </summary>
    [HttpGet("{id}/service-logs")]
    public async Task<ActionResult<IReadOnlyList<Heimdall.Backend.Api.Dtos.MachineServiceLogDto>>> GetServiceLogs(
        string id, [FromQuery] int limit = 100, [FromQuery] DateTimeOffset? before = null)
    {
        if (_context == null) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        var machineId = Guid.TryParse(id, out var g) ? g : await FindMachineIdByIdentifierAsync(id);
        // Machines are tenant-filtered (BaseInventoryItem); the journal rows carry no organization.
        if (!machineId.HasValue || !await _context.Machines.AnyAsync(m => m.Id == machineId.Value)) return NotFound();

        var query = _context.MachineServiceLogs.AsNoTracking().Where(l => l.MachineId == machineId.Value);
        if (before.HasValue) query = query.Where(l => l.Timestamp < before.Value);
        var logs = await query
            .OrderByDescending(l => l.Timestamp)
            .Take(Math.Clamp(limit, 1, MaxServiceLogPage))
            .ToListAsync();
        return Ok(logs.Select(Heimdall.Backend.Api.Dtos.MachineServiceLogDto.From).ToList());
    }

    [HttpGet("{id}/sub-machines")]
    public async Task<ActionResult<List<Heimdall.Backend.Api.Dtos.SubMachineSummaryDto>>> GetSubMachines(string id)
    {
        var targetGuid = Guid.TryParse(id, out var g) ? g : await FindMachineIdByIdentifierAsync(id);
        if (!targetGuid.HasValue) return Ok(new List<Heimdall.Backend.Api.Dtos.SubMachineSummaryDto>());
        var subMachines = await _stationRepository.GetSubMachinesAsync(targetGuid.Value);
        return Ok(subMachines.Select(Heimdall.Backend.Api.Dtos.SubMachineSummaryDto.From).ToList());
    }

    [HttpPost("{id}/sub-machines")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<Machine>> AddSubMachine(Guid id, [FromBody] Machine subMachine)
    {
        // A sub-station belongs to its parent's organisation: the people it names are members of it (security review r10 A3-3).
        if (_context != null && await _context.Machines.AsNoTracking().Where(m => m.Id == id).Select(m => new { m.OrganizationId }).FirstOrDefaultAsync() is { } parent
            && await CheckStationPeopleAsync(parent.OrganizationId, subMachine.PreferredTechnicianId, subMachine.SpocUserId, subMachine.OwnerUserId) is { } refused)
        {
            return refused;
        }
        var added = await _stationRepository.AddSubMachineAsync(id, subMachine);
        if (added == null) return NotFound($"Parent machine '{id}' was not found.");
        return CreatedAtAction(nameof(GetMachine), new { id = added.Id }, added);
    }

    [HttpDelete("{id}/sub-machines/{subMachineId}")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> RemoveSubMachine(Guid id, Guid subMachineId)
    {
        var success = await _stationRepository.RemoveSubMachineAsync(id, subMachineId);
        if (!success) return NotFound();
        return NoContent();
    }

    [HttpPost]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<Machine>> CreateMachine(Machine machine)
    {
        // Mass-assignment guard: never persist the client-bound entity graph directly. Only
        // descriptive fields are copied; identity, tenant, lifecycle, audit timestamps and
        // navigation graphs are server-controlled. Hierarchy goes through POST {id}/sub-machines,
        // which performs cycle detection.
        var (orgId, allowed) = await ResolveTargetOrganizationAsync(machine.OrganizationId);
        if (!allowed) return Forbid();
        if (machine.ParentMachineId != null)
            return BadRequest(new { error = "Use POST /api/v1/machine/{parentId}/sub-machines to create child machines." });
        if (await CheckStationPeopleAsync(orgId, machine.PreferredTechnicianId, machine.SpocUserId, machine.OwnerUserId) is { } refused) return refused;

        var sanitized = new Machine
        {
            Id = Guid.NewGuid(),
            Name = machine.Name,
            DisplayName = machine.DisplayName,
            OrganizationId = orgId,
            PlantId = machine.PlantId,
            CustomIdentifier = machine.CustomIdentifier,
            Barcode = machine.Barcode,
            SerialNumber = machine.SerialNumber,
            MachineType = machine.MachineType,
            Criticality = machine.Criticality,
            Technologies = machine.Technologies ?? new List<string>(),
            Spoc = machine.Spoc,
            SpocUserId = machine.SpocUserId,
            Owner = machine.Owner,
            OwnerUserId = machine.OwnerUserId,
            GroupId = machine.GroupId,
            SubLineGroupId = machine.SubLineGroupId,
            LineGroupId = machine.LineGroupId,
            ProjectGroupId = machine.ProjectGroupId,
            BusinessUnitGroupId = machine.BusinessUnitGroupId,
            CellType = machine.CellType,
            FloorPlanId = machine.FloorPlanId,
            PinnedObjectHandle = machine.PinnedObjectHandle,
            SpatialTransformJson = machine.SpatialTransformJson,
            UserTags = machine.UserTags ?? new List<string>(),
            CustomFieldsJson = machine.CustomFieldsJson,
            ManufacturerId = machine.ManufacturerId,
            SupplierId = machine.SupplierId,
            PurchaseDate = machine.PurchaseDate,
            CostInHUF = machine.CostInHUF,
            PreferredTechnicianId = machine.PreferredTechnicianId,
            PreferredTechnicianName = machine.PreferredTechnicianName,
            Status = "active",
        };

        Machine created;
        try
        {
            created = await _stationRepository.CreateAsync(sanitized);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        return CreatedAtAction(nameof(GetMachine), new { id = created.Id }, created);
    }

    [HttpPut("{id}")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> UpdateMachine(Guid id, [FromBody] Heimdall.Backend.Api.Dtos.MachineUpdateDto update)
    {
        if ((!string.IsNullOrWhiteSpace(update.SpocUserId) || !string.IsNullOrWhiteSpace(update.OwnerUserId)) && _context != null
            && await _context.Machines.AsNoTracking().Where(m => m.Id == id).Select(m => new { m.OrganizationId }).FirstOrDefaultAsync() is { } station
            && await CheckStationPeopleAsync(station.OrganizationId, null, update.SpocUserId, update.OwnerUserId) is { } refused)
        {
            return refused;
        }
        Machine? updated;
        try
        {
            updated = await _stationRepository.UpdateAsync(
            id,
            update.Name,
            update.CustomIdentifier,
            update.PinnedObjectHandle,
            null,
            update.ControllerIds,
            update.Spoc,
            update.SpocUserId,
            update.Owner,
            update.OwnerUserId,
            update.SubLineGroupId,
            update.LineGroupId,
            update.ProjectGroupId,
            update.BusinessUnitGroupId,
            update.ParentMachineId,
            update.SubMachineIndex,
            update.CellType
        );
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        if (updated == null) return NotFound();
        return NoContent();
    }

    /// <summary>Statuses <see cref="UpdateMachineStatus"/> sets for a role in <c>MaintenanceOperations</c> (maintenance on / off).</summary>
    public static readonly IReadOnlySet<string> OperationalStatuses = new HashSet<string>(StringComparer.Ordinal) { "active", "maintenance" };

    /// <summary>Statuses <see cref="UpdateMachineStatus"/> sets only with <c>EndpointConfigManagement</c> (taking a station out of use).</summary>
    public static readonly IReadOnlySet<string> ConfigurationStatuses = new HashSet<string>(StringComparer.Ordinal) { "inactive" };

    /// <summary>Retired statuses: set only by <see cref="DecommissionMachine"/> (with its reason), never by the status endpoint.</summary>
    public static readonly IReadOnlySet<string> RetiredStatuses = new HashSet<string>(StringComparer.Ordinal) { "decommissioned", "dismantled" };

    /// <summary>
    /// Sets a station's operational status (any case; stored lower-case). <c>active</c> and <c>maintenance</c> need
    /// <c>MaintenanceOperations</c>; <c>inactive</c>, and any change of a retired station, need
    /// <c>EndpointConfigManagement</c> (403). <c>decommissioned</c> / <c>dismantled</c> are refused (400): retiring a
    /// station goes through <c>POST {id}/decommission</c>, which records the reason (alert sweeps and predictive
    /// maintenance skip retired stations). Any other value is 400.
    /// </summary>
    [HttpPut("{id}/status")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> UpdateMachineStatus(Guid id, [FromBody] Heimdall.Backend.Api.Dtos.MachineStatusUpdateDto update)
    {
        // The web app calls this directly (its BFF route refused a missing status); an empty status is no status.
        if (string.IsNullOrWhiteSpace(update?.Status))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MissingRequiredField, "A status is required."));
        }
        var status = update.Status.Trim().ToLowerInvariant();
        if (RetiredStatuses.Contains(status))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                $"A station is retired with POST /api/v1/Machine/{{id}}/decommission (with a reason), not with the status endpoint."));
        }
        if (!OperationalStatuses.Contains(status) && !ConfigurationStatuses.Contains(status))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                $"Unknown status '{update.Status.Trim()}': one of {string.Join(", ", OperationalStatuses.Concat(ConfigurationStatuses))}."));
        }

        var current = _context == null
            ? (await _stationRepository.GetByIdAsync(id))?.Status
            : await _context.Machines.AsNoTracking().Where(m => m.Id == id).Select(m => m.Status).FirstOrDefaultAsync();
        var retired = current != null && RetiredStatuses.Contains(current.Trim().ToLowerInvariant());
        if ((ConfigurationStatuses.Contains(status) || retired) && !await HasPolicyAsync(AuthorizationPolicies.EndpointConfigManagement))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                retired
                    ? "Only roles that configure stations bring a retired station back into use."
                    : $"Only roles that configure stations set the status '{status}'."));
        }

        var machine = await _stationRepository.UpdateStatusAsync(id, status);
        if (machine == null) return NotFound();
        return Ok(new { machine.Id, machine.Status });
    }

    /// <summary>True when the caller satisfies <paramref name="policy"/>; false without an authorization service (fail closed).</summary>
    private async Task<bool> HasPolicyAsync(string policy) =>
        _authorizationService != null && User != null && (await _authorizationService.AuthorizeAsync(User, policy)).Succeeded;

    [HttpPost("{id}/decommission")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> DecommissionMachine(Guid id, [FromBody] Heimdall.Backend.Api.Dtos.MachineDecommissionDto decommission)
    {
        // A decommissioning is recorded with its reason (the station's lifecycle history); the web app's BFF route
        // used to refuse a blank one, and the browser now calls this endpoint directly.
        if (string.IsNullOrWhiteSpace(decommission?.Reason))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MissingRequiredField, "A decommission reason is required."));
        }
        var machine = await _stationRepository.DecommissionAsync(
            id,
            decommission.Reason,
            decommission.TargetDisposition,
            decommission.PartsHandling,
            decommission.DecommissionDate
        );

        if (machine == null) return NotFound();
        return Ok(new
        {
            machine.Id,
            machine.Status,
            machine.DecommissionReason,
            machine.DecommissionDate,
            machine.DecommissionDisposition
        });
    }

    [HttpGet("organization-types")]
    public async Task<IActionResult> GetOrganizationMachineTypes([FromQuery] string? organizationId = null)
    {
        var (orgId, allowed) = await ResolveTargetOrganizationAsync(organizationId);
        if (!allowed) return Forbid();

        if (_templateService != null)
            await _templateService.SeedDefaultTemplatesIfEmptyAsync(HttpContext?.RequestAborted ?? default);
        var allMachineTemplates = _templateService != null
            ? await _templateService.GetTemplatesAsync(new Heimdall.Contracts.Templates.TemplateQueryFilterDto { TemplateType = "machine" })
            : new List<Heimdall.Contracts.Templates.GenericTemplateDto>();

        var allCategories = allMachineTemplates.Select(t => t.Category).Distinct().OrderBy(c => c).ToList();
        if (allCategories.Count == 0)
        {
            allCategories = new List<string> { "SMT", "Inspection", "Soldering", "Depaneling", "Dispensing", "Fastening", "Testing", "Assembly", "Robotics" };
        }

        List<string> enabledCategories = new();
        if (_context != null)
        {
            var typesKey = MachineTypesKey(orgId);
            var setting = await _context.SystemSettings
                .FirstOrDefaultAsync(s => s.Key == typesKey || s.Category == typesKey);
            if (setting != null && !string.IsNullOrWhiteSpace(setting.ValueJson))
            {
                try
                {
                    var parsed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(setting.ValueJson);
                    if (parsed != null) enabledCategories = parsed;
                }
                catch (System.Text.Json.JsonException)
                {
                    // Unreadable setting: treated as "nothing configured", i.e. all categories below.
                }
            }
        }

        if (enabledCategories.Count == 0)
        {
            // Default: all categories enabled
            enabledCategories = new List<string>(allCategories);
        }

        return Ok(new
        {
            OrganizationId = orgId,
            AllCategories = allCategories,
            EnabledCategories = enabledCategories,
            Templates = allMachineTemplates.Select(t => new
            {
                t.Id,
                t.Code,
                t.Name,
                t.Category,
                t.Icon,
                IsEnabled = enabledCategories.Contains(t.Category, StringComparer.OrdinalIgnoreCase)
            }).ToList()
        });
    }

    [HttpPut("organization-types")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<IActionResult> UpdateOrganizationMachineTypes([FromBody] Heimdall.Contracts.Templates.OrganizationMachineTypeFilterDto dto)
    {
        var (orgId, allowed) = await ResolveTargetOrganizationAsync(dto.OrganizationId);
        if (!allowed) return Forbid();

        if (_context == null) return Ok(new { success = true, enabledCategories = dto.EnabledCategories });

        var key = MachineTypesKey(orgId);
        var setting = await _context.SystemSettings.FirstOrDefaultAsync(s => s.Key == key);
        var json = System.Text.Json.JsonSerializer.Serialize(dto.EnabledCategories);

        if (setting == null)
        {
            setting = new SystemSetting
            {
                Key = key,
                Category = key,
                ValueJson = json,
                UpdatedBy = User?.Identity?.Name ?? "system",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _context.SystemSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = json;
            setting.UpdatedBy = User?.Identity?.Name ?? "system";
            setting.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await _context.SaveChangesAsync();
        return Ok(new { success = true, organizationId = orgId, enabledCategories = dto.EnabledCategories });
    }
}
