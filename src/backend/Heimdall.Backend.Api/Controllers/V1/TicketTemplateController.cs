namespace Heimdall.Backend.Api.Controllers.V1;

using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services.ErrorCatalog;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Ticket error-template catalogue (formerly held in BFF memory). Organization-scoped like the skills catalogue:
/// tenants read their own plus shared templates and write only their own; shared ones only platform administrators.
/// Writes need <see cref="AuthorizationPolicies.FunctionalSettingsManagement"/>.
/// The catalogue is versioned (<see cref="ErrorCatalogVersioning"/>): every write that changes a definition's content
/// (numeric code, name or any other field) records a new immutable version and one new catalog revision; unchanged
/// writes record nothing.
/// </summary>
[ApiController]
[Route("api/v1/ticket-templates")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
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
        // One writer of the catalog at a time (its next revision), from before the duplicate checks to the commit.
        await using var write = await ErrorCatalogVersioning.BeginWriteAsync(_db, organizationId, cancellationToken);
        var code = dto.ErrorCode.Trim().ToUpperInvariant();
        if (await _db.TicketErrorTemplates.IgnoreQueryFilters().AnyAsync(t => t.OrganizationId == organizationId && t.ErrorCode == code, cancellationToken))
            return Conflict(new ApiError(ErrorCode.InvalidInput, $"A template with error code '{code}' already exists."));

        var template = new TicketErrorTemplate { Id = Guid.NewGuid(), OrganizationId = organizationId, CreatedAt = DateTimeOffset.UtcNow };
        dto.ApplyTo(template);
        template.UpdatedAt = template.CreatedAt;
        template.UpdatedBy = User.Identity?.Name;
        _db.TicketErrorTemplates.Add(template);
        if (await NumericConflictAsync(organizationId, cancellationToken) is { } conflict) return conflict;
        await ErrorCatalogVersioning.RecordAsync(_db, organizationId, new[] { template }, Array.Empty<TicketErrorTemplate>(),
            User.Identity?.Name, "create", cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await write.CommitAsync(cancellationToken);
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
        await using var write = await ErrorCatalogVersioning.BeginWriteAsync(_db, template.OrganizationId, cancellationToken);
        var code = dto.ErrorCode.Trim().ToUpperInvariant();
        if (await _db.TicketErrorTemplates.IgnoreQueryFilters().AnyAsync(t => t.Id != id && t.OrganizationId == template.OrganizationId && t.ErrorCode == code, cancellationToken))
            return Conflict(new ApiError(ErrorCode.InvalidInput, $"A template with error code '{code}' already exists."));

        dto.ApplyTo(template);
        if (await NumericConflictAsync(template.OrganizationId, cancellationToken) is { } conflict) return conflict;
        // Auto-bump: a new version only when the content (number, name or any other field) changed.
        if (await ErrorCatalogVersioning.RecordAsync(_db, template.OrganizationId, new[] { template }, Array.Empty<TicketErrorTemplate>(),
                User.Identity?.Name, "update", cancellationToken) != null)
        {
            template.UpdatedAt = DateTimeOffset.UtcNow;
            template.UpdatedBy = User.Identity?.Name;
        }
        await _db.SaveChangesAsync(cancellationToken);
        await write.CommitAsync(cancellationToken);
        return Ok(TicketErrorTemplateDto.From(template));
    }

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var template = await _db.TicketErrorTemplates.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (template == null) return NotFound();
        if (!MayWrite(template.OrganizationId)) return Forbidden("Shared templates can only be changed by platform administrators.");
        await using var write = await ErrorCatalogVersioning.BeginWriteAsync(_db, template.OrganizationId, cancellationToken);
        // The definition's versions stay (tickets keep resolving to them); a retired version marks the deletion.
        await ErrorCatalogVersioning.RecordAsync(_db, template.OrganizationId, Array.Empty<TicketErrorTemplate>(), new[] { template },
            User.Identity?.Name, "delete", cancellationToken);
        _db.TicketErrorTemplates.Remove(template);
        await _db.SaveChangesAsync(cancellationToken);
        await write.CommitAsync(cancellationToken);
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
        await using var write = await ErrorCatalogVersioning.BeginWriteAsync(_db, target, cancellationToken);

        // Identity of an entry: its definition id, else its (current) name, else its numeric code - so an import that
        // renames a definition but keeps its number (or keeps the id) is a rename, not a new definition.
        var stored = await _db.TicketErrorTemplates.IgnoreQueryFilters().Where(t => t.OrganizationId == target).ToListAsync(cancellationToken);
        var byId = stored.ToDictionary(t => t.Id);
        var byName = stored.ToDictionary(t => t.ErrorCode);
        var byNumber = stored.Where(t => t.NumericCode != null).GroupBy(t => t.NumericCode!.Value).ToDictionary(g => g.Key, g => g.First());
        var matched = new HashSet<Guid>();
        var touched = new List<TicketErrorTemplate>();
        int created = 0;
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
            TicketErrorTemplate? template = null;
            if (dto.Id != Guid.Empty) byId.TryGetValue(dto.Id, out template);
            if (template == null) byName.TryGetValue(code, out template);
            if (template == null && dto.NumericCode is int number && byNumber.TryGetValue(number, out var byCode) && !matched.Contains(byCode.Id))
                template = byCode;
            if (template == null)
            {
                template = new TicketErrorTemplate { Id = Guid.NewGuid(), OrganizationId = target, CreatedAt = now, UpdatedAt = now, UpdatedBy = User.Identity?.Name };
                _db.TicketErrorTemplates.Add(template);
                created++;
            }
            if (byName.TryGetValue(template.ErrorCode, out var named) && named == template) byName.Remove(template.ErrorCode);
            dto.ApplyTo(template);
            byName[template.ErrorCode] = template;
            matched.Add(template.Id);
            if (!touched.Contains(template)) touched.Add(template);
        }

        var all = stored.Concat(touched).Distinct().ToList();
        var duplicates = all.GroupBy(t => t.ErrorCode).Where(g => g.Count() > 1).Select(g => $"error code {g.Key} is used more than once")
            .Concat(all.Where(t => t.NumericCode != null).GroupBy(t => t.NumericCode!.Value).Where(g => g.Count() > 1)
                .Select(g => $"numeric code {g.Key} is used by {string.Join(", ", g.Select(t => t.ErrorCode).OrderBy(c => c))}"))
            .ToList();
        if (duplicates.Count > 0)
            return Conflict(new ApiError(ErrorCode.InvalidInput, "The import would leave the catalog ambiguous: " + string.Join("; ", duplicates) + "."));

        var revision = await ErrorCatalogVersioning.RecordAsync(_db, target, touched, Array.Empty<TicketErrorTemplate>(),
            User.Identity?.Name, "import", cancellationToken);
        int updated = 0, unchanged = 0;
        foreach (var template in touched.Where(t => byId.ContainsKey(t.Id)))
        {
            // Existing definitions: changed when the import gave them a new version.
            if (_db.TicketErrorTemplateVersions.Local.Any(v => v.TemplateId == template.Id && _db.Entry(v).State == EntityState.Added))
            {
                updated++;
                template.UpdatedAt = now;
                template.UpdatedBy = User.Identity?.Name;
            }
            else unchanged++;
        }
        await _db.SaveChangesAsync(cancellationToken);
        var current = revision?.Revision ?? await ErrorCatalogVersioning.CurrentRevisionAsync(_db, target, cancellationToken);
        await write.CommitAsync(cancellationToken);
        return Ok(new TicketErrorTemplateImportResultDto(created, updated, rejected, unchanged, current));
    }

    /// <summary>409 when two current definitions of the catalog would share a numeric code.</summary>
    private async Task<ActionResult?> NumericConflictAsync(string? organizationId, CancellationToken cancellationToken)
    {
        var conflicts = await ErrorCatalogVersioning.NumericCodeConflictsAsync(_db, organizationId, cancellationToken);
        return conflicts.Count == 0 ? null : Conflict(new ApiError(ErrorCode.InvalidInput, string.Join("; ", conflicts) + "."));
    }

    /// <summary>All versions of one definition, newest first (also for deleted definitions, whose versions stay).</summary>
    [HttpGet("{id:guid}/versions")]
    public async Task<ActionResult<List<TicketErrorTemplateVersionDto>>> Versions(Guid id, CancellationToken cancellationToken)
    {
        // The tenant query filter applies: another organization's definition has no visible versions.
        var versions = await _db.TicketErrorTemplateVersions.AsNoTracking().Where(v => v.TemplateId == id)
            .OrderByDescending(v => v.Version).ToListAsync(cancellationToken);
        return versions.Count == 0 ? NotFound() : Ok(versions.Select(TicketErrorTemplateVersionDto.From).ToList());
    }

    /// <summary>One version of a definition (what a ticket's <c>errorDefinitionId</c> + <c>errorDefinitionVersion</c> point at).</summary>
    [HttpGet("{id:guid}/versions/{version:int}")]
    public async Task<ActionResult<TicketErrorTemplateVersionDto>> Version(Guid id, int version, CancellationToken cancellationToken)
    {
        var row = await _db.TicketErrorTemplateVersions.AsNoTracking().FirstOrDefaultAsync(v => v.TemplateId == id && v.Version == version, cancellationToken);
        return row == null ? NotFound() : Ok(TicketErrorTemplateVersionDto.From(row));
    }

    /// <summary>
    /// The caller's error catalog: current revision (what PLC programs report as <c>catalogVersion</c>) and the
    /// revision history, newest first. Platform administrators pick it with <c>organizationId</c> (none: shared).
    /// </summary>
    [HttpGet("catalog")]
    public async Task<ActionResult<ErrorCatalogDto>> Catalog([FromQuery] string? organizationId, [FromQuery] int limit = 50, CancellationToken cancellationToken = default)
    {
        var target = Scope == TenantScopeMiddleware.NoOrganizationSentinel ? null : TargetOrganization(organizationId);
        var key = ErrorCatalogVersioning.KeyOf(target);
        var revisions = await _db.ErrorCatalogRevisions.IgnoreQueryFilters().AsNoTracking().Where(r => r.OrganizationKey == key)
            .OrderByDescending(r => r.Revision).Take(Math.Clamp(limit, 1, 500)).ToListAsync(cancellationToken);
        return Ok(new ErrorCatalogDto
        {
            OrganizationId = target,
            Revision = revisions.FirstOrDefault()?.Revision ?? 0,
            Definitions = await _db.TicketErrorTemplates.IgnoreQueryFilters().CountAsync(t => t.OrganizationId == target, cancellationToken),
            Revisions = revisions.Select(r => new ErrorCatalogRevisionDto(r.Revision, r.ChangedDefinitions, r.Source, r.CreatedBy, r.CreatedAt)).ToList()
        });
    }

    /// <summary>
    /// Resolves a code the way opening a ticket would (<see cref="ErrorCodeResolver"/>): <c>code</c> (legacy alarm code),
    /// <c>number</c>, <c>name</c>, <c>catalogVersion</c>, <c>errorVersion</c>. For PLC integrators checking their numbering.
    /// </summary>
    [HttpGet("resolve")]
    public async Task<ActionResult<ErrorResolutionDto>> Resolve([FromQuery] string? code, [FromQuery] int? number, [FromQuery] string? name,
        [FromQuery] int? catalogVersion, [FromQuery] int? errorVersion, [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var reference = ErrorReference.From(code, number, name, catalogVersion, errorVersion);
        if (reference.IsEmpty) return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "code, number or name is required."));
        var target = Scope == TenantScopeMiddleware.NoOrganizationSentinel ? null : TargetOrganization(organizationId);
        var result = await ErrorCodeResolver.ResolveAsync(_db, target, reference, cancellationToken);
        return Ok(new ErrorResolutionDto
        {
            Resolution = result.Kind,
            DefinitionId = result.DefinitionId,
            Version = result.Version,
            CatalogRevision = result.CatalogRevision,
            Definition = result.Snapshot == null ? null : TicketErrorTemplateVersionDto.From(result.Snapshot)
        });
    }
}
