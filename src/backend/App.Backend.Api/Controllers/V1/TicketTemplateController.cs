namespace App.Backend.Api.Controllers.V1;

using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using App.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Ticket error-template catalogue (formerly held in BFF memory). Organization-scoped like the skills catalogue:
/// tenants read their own plus shared templates and write only their own; shared ones only platform administrators.
/// Writes need <see cref="AuthorizationPolicies.FunctionalSettingsManagement"/>.
/// </summary>
[ApiController]
[Route("api/v1/ticket-templates")]
[Authorize]
public class TicketTemplateController : ControllerBase
{
    /// <summary>Most templates one import may carry.</summary>
    public const int MaxImportCount = 1000;

    private readonly AppDbContext _db;

    public TicketTemplateController(AppDbContext db) => _db = db;

    private string? Scope => TenantScopeMiddleware.RequestScope(HttpContext);

    private bool MayWrite(string? organizationId) => Scope == null || (organizationId != null && organizationId == Scope);

    private ObjectResult Forbidden(string message) => StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, message));

    /// <summary>Organization a new template gets: the caller's, or for platform administrators the requested one (null = shared).</summary>
    private string? TargetOrganization(string? requested) => Scope ?? (string.IsNullOrWhiteSpace(requested) ? null : requested.Trim());

    /// <summary>Templates filtered by <c>category</c>, <c>machineType</c> (substring) and <c>search</c> / <c>q</c>.</summary>
    [HttpGet]
    public async Task<ActionResult<TicketErrorTemplateListDto>> List([FromQuery] string? category, [FromQuery] string? machineType,
        [FromQuery] string? search, [FromQuery] string? q, CancellationToken cancellationToken)
    {
        var all = (await _db.TicketErrorTemplates.AsNoTracking().OrderBy(t => t.Category).ThenBy(t => t.ErrorCode).ToListAsync(cancellationToken))
            .Select(TicketErrorTemplateDto.From).ToList();

        IEnumerable<TicketErrorTemplateDto> filtered = all;
        if (!string.IsNullOrWhiteSpace(category) && !category.Equals("all", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(t => t.Category.Equals(category.Trim(), StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(machineType) && !machineType.Equals("all", StringComparison.OrdinalIgnoreCase))
            filtered = filtered.Where(t => t.AffectedMachineTypes.Any(m => m.Contains(machineType.Trim(), StringComparison.OrdinalIgnoreCase)));
        var text = (search ?? q)?.Trim();
        if (!string.IsNullOrEmpty(text))
        {
            bool Has(string? value) => value?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
            filtered = filtered.Where(t => Has(t.ErrorCode) || Has(t.ShortDescription) || Has(t.DetailedDescription) || Has(t.ErrorGroup)
                                           || t.DefaultTags.Any(Has) || t.AffectedMachineTypes.Any(Has));
        }

        var templates = filtered.ToList();
        return Ok(new TicketErrorTemplateListDto
        {
            Templates = templates,
            Total = templates.Count,
            Categories = all.Select(t => t.Category).Distinct().ToList(),
            ErrorGroups = all.Select(t => t.ErrorGroup).Distinct().ToList()
        });
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<TicketErrorTemplateDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var template = await _db.TicketErrorTemplates.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        return template == null ? NotFound() : Ok(TicketErrorTemplateDto.From(template));
    }

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<TicketErrorTemplateDto>> Create([FromBody] TicketErrorTemplateDto dto, CancellationToken cancellationToken)
    {
        if (dto.Validate() is { } error) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return Forbidden("Select an active organization to manage its templates.");
        var organizationId = TargetOrganization(dto.OrganizationId);
        var code = dto.ErrorCode.Trim().ToUpperInvariant();
        if (await _db.TicketErrorTemplates.IgnoreQueryFilters().AnyAsync(t => t.OrganizationId == organizationId && t.ErrorCode == code, cancellationToken))
            return Conflict(new ApiError(ErrorCode.InvalidInput, $"A template with error code '{code}' already exists."));

        var template = new TicketErrorTemplate { Id = Guid.NewGuid(), OrganizationId = organizationId, CreatedAt = DateTimeOffset.UtcNow };
        dto.ApplyTo(template);
        template.UpdatedAt = template.CreatedAt;
        template.UpdatedBy = User.Identity?.Name;
        _db.TicketErrorTemplates.Add(template);
        await _db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = template.Id }, TicketErrorTemplateDto.From(template));
    }

    [HttpPut("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<TicketErrorTemplateDto>> Update(Guid id, [FromBody] TicketErrorTemplateDto dto, CancellationToken cancellationToken)
    {
        if (dto.Validate() is { } error) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));
        var template = await _db.TicketErrorTemplates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (template == null) return NotFound();
        if (!MayWrite(template.OrganizationId)) return Forbidden("Shared templates can only be changed by platform administrators.");
        var code = dto.ErrorCode.Trim().ToUpperInvariant();
        if (await _db.TicketErrorTemplates.IgnoreQueryFilters().AnyAsync(t => t.Id != id && t.OrganizationId == template.OrganizationId && t.ErrorCode == code, cancellationToken))
            return Conflict(new ApiError(ErrorCode.InvalidInput, $"A template with error code '{code}' already exists."));

        dto.ApplyTo(template);
        template.UpdatedAt = DateTimeOffset.UtcNow;
        template.UpdatedBy = User.Identity?.Name;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(TicketErrorTemplateDto.From(template));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var template = await _db.TicketErrorTemplates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (template == null) return NotFound();
        if (!MayWrite(template.OrganizationId)) return Forbidden("Shared templates can only be changed by platform administrators.");
        _db.TicketErrorTemplates.Remove(template);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Creates or updates templates by error code within the target organization (the BFF's former seed catalogue, a
    /// customer's catalogue export). Invalid entries are reported, not fatal.
    /// </summary>
    [HttpPost("import")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<TicketErrorTemplateImportResultDto>> Import([FromBody] List<TicketErrorTemplateDto> templates,
        [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        if (templates == null || templates.Count == 0) return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "No templates."));
        if (templates.Count > MaxImportCount) return BadRequest(new ApiError(ErrorCode.InvalidInput, $"At most {MaxImportCount} templates per import."));
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return Forbidden("Select an active organization to manage its templates.");
        var target = TargetOrganization(organizationId);

        var existing = await _db.TicketErrorTemplates.IgnoreQueryFilters().Where(t => t.OrganizationId == target).ToDictionaryAsync(t => t.ErrorCode, cancellationToken);
        int created = 0, updated = 0;
        var rejected = new List<string>();
        var now = DateTimeOffset.UtcNow;
        foreach (var dto in templates)
        {
            if (dto.Validate() is { } error)
            {
                rejected.Add($"{dto.ErrorCode}: {error}");
                continue;
            }
            var code = dto.ErrorCode.Trim().ToUpperInvariant();
            if (!existing.TryGetValue(code, out var template))
            {
                template = new TicketErrorTemplate { Id = Guid.NewGuid(), OrganizationId = target, CreatedAt = now };
                _db.TicketErrorTemplates.Add(template);
                existing[code] = template;
                created++;
            }
            else
            {
                updated++;
            }
            dto.ApplyTo(template);
            template.UpdatedAt = now;
            template.UpdatedBy = User.Identity?.Name;
        }
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new TicketErrorTemplateImportResultDto(created, updated, rejected));
    }
}
