namespace App.Backend.Api.Controllers.V1;

using System.Text.RegularExpressions;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Contracts.Errors;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Parts-inventory catalogues (formerly BFF in-process stores): suppliers, asset templates and machine spare-part
/// policies. Organization-scoped like the ticket templates: tenants read their own plus shared entries and write only
/// their own; shared ones only platform administrators. Entries are addressed by their catalogue key (the BFF's
/// string id), unique per organization; a tenant's own entry wins over a shared one with the same key, and a new
/// key may not clash with a shared one. Writes need <see cref="AuthorizationPolicies.ComponentManagement"/>.
/// </summary>
[ApiController]
[Route("api/v1/parts-catalogue")]
[Authorize]
public partial class PartsCatalogueController : ControllerBase
{
    private readonly AppDbContext _db;

    public PartsCatalogueController(AppDbContext db) => _db = db;

    private string? Scope => TenantScopeMiddleware.RequestScope(HttpContext);

    private bool MayWrite(string? organizationId) => Scope == null || (organizationId != null && organizationId == Scope);

    private ObjectResult Forbidden(string message) => StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, message));

    private ObjectResult NoOrganization() => Forbidden("Select an active organization to manage its parts catalogue.");

    private ObjectResult SharedEntry() => Forbidden("Shared catalogue entries can only be changed by platform administrators.");

    private static BadRequestObjectResult Invalid(string message) => new(new ApiError(ErrorCode.InvalidInput, message));

    private static ConflictObjectResult Taken(string key) => new(new ApiError(ErrorCode.InvalidInput, $"A catalogue entry with id '{key}' already exists."));

    /// <summary>Organization a new entry gets: the caller's, or for platform administrators the requested one (null = shared).</summary>
    private string? TargetOrganization(string? requested) => Scope ?? PartsCatalogueRules.Trimmed(requested);

    /// <summary>The visible entry with <paramref name="key"/>, the caller's own before a shared one.</summary>
    private static Task<T?> FindAsync<T>(IQueryable<T> set, string key, CancellationToken ct) where T : class, ITenantCatalogueEntry =>
        set.Where(e => e.Key == key).OrderBy(e => e.OrganizationId == null).FirstOrDefaultAsync(ct);

    /// <summary>
    /// True when <paramref name="key"/> is in use where an entry of <paramref name="organizationId"/> would clash: in
    /// that organization or among the shared entries. Other organizations' keys are not consulted for a tenant; a new
    /// shared key must be unused everywhere.
    /// </summary>
    private static Task<bool> KeyTakenAsync<T>(DbSet<T> set, string key, string? organizationId, CancellationToken ct) where T : class, ITenantCatalogueEntry =>
        set.IgnoreQueryFilters().AnyAsync(e => e.Key == key && (organizationId == null || e.OrganizationId == null || e.OrganizationId == organizationId), ct);

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonSlug();

    // ------------------------------------------------------------------ suppliers

    /// <summary>Suppliers by name.</summary>
    [HttpGet("suppliers")]
    public async Task<ActionResult<List<InventorySupplierDto>>> ListSuppliers(CancellationToken ct) =>
        (await _db.InventorySuppliers.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct)).Select(InventorySupplierDto.From).ToList();

    [HttpGet("suppliers/{id}")]
    public async Task<ActionResult<InventorySupplierDto>> GetSupplier(string id, CancellationToken ct) =>
        await FindAsync(_db.InventorySuppliers.AsNoTracking(), id, ct) is { } s ? InventorySupplierDto.From(s) : NotFound();

    [HttpPost("suppliers")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<InventorySupplierDto>> CreateSupplier([FromBody] InventorySupplierDto dto, CancellationToken ct)
    {
        if (dto.Validate() is { } error) return Invalid(error);
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();
        var organizationId = TargetOrganization(dto.OrganizationId);
        var key = PartsCatalogueRules.Trimmed(dto.Id) ?? PartsCatalogueRules.NewKey("supp");
        if (await KeyTakenAsync(_db.InventorySuppliers, key, organizationId, ct)) return Taken(key);

        var supplier = new InventorySupplier { OrganizationId = organizationId, Key = key };
        dto.ApplyTo(supplier);
        _db.InventorySuppliers.Add(supplier);
        await _db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(GetSupplier), new { id = key }, InventorySupplierDto.From(supplier));
    }

    /// <summary>Replaces the supplier's fields (the id stays).</summary>
    [HttpPut("suppliers/{id}")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<InventorySupplierDto>> UpdateSupplier(string id, [FromBody] InventorySupplierDto dto, CancellationToken ct)
    {
        dto.Id = null;
        if (dto.Validate() is { } error) return Invalid(error);
        var supplier = await FindAsync(_db.InventorySuppliers, id, ct);
        if (supplier == null) return NotFound();
        if (!MayWrite(supplier.OrganizationId)) return SharedEntry();
        dto.ApplyTo(supplier);
        supplier.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return InventorySupplierDto.From(supplier);
    }

    [HttpDelete("suppliers/{id}")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<IActionResult> DeleteSupplier(string id, CancellationToken ct)
    {
        var supplier = await FindAsync(_db.InventorySuppliers, id, ct);
        if (supplier == null) return NotFound();
        if (!MayWrite(supplier.OrganizationId)) return SharedEntry();
        _db.InventorySuppliers.Remove(supplier);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    // ------------------------------------------------------------------ asset templates

    /// <summary>Asset templates by name (without instances: parts are not in the backend yet).</summary>
    [HttpGet("asset-templates")]
    public async Task<ActionResult<List<InventoryAssetTemplateDto>>> ListAssetTemplates(CancellationToken ct) =>
        (await _db.InventoryAssetTemplates.AsNoTracking().OrderBy(t => t.Name).ToListAsync(ct)).Select(InventoryAssetTemplateDto.From).ToList();

    [HttpGet("asset-templates/{id}")]
    public async Task<ActionResult<InventoryAssetTemplateDto>> GetAssetTemplate(string id, CancellationToken ct) =>
        await FindAsync(_db.InventoryAssetTemplates.AsNoTracking(), id, ct) is { } t ? InventoryAssetTemplateDto.From(t) : NotFound();

    /// <summary>Null when <paramref name="parentKey"/> is a visible template and not a descendant of <paramref name="key"/>.</summary>
    private async Task<string?> CheckParentAsync(string key, string? parentKey, CancellationToken ct)
    {
        if (parentKey == null) return null;
        var visited = new HashSet<string>(StringComparer.Ordinal) { key };
        for (var current = parentKey; current != null; )
        {
            if (!visited.Add(current)) return "Circular template inheritance.";
            if (visited.Count > 32) return "Template inheritance is limited to 32 levels.";
            var parent = await FindAsync(_db.InventoryAssetTemplates.AsNoTracking(), current, ct);
            if (parent == null) return current == parentKey ? $"Parent template '{parentKey}' does not exist." : null;
            current = parent.ExtendsTemplateKey;
        }
        return null;
    }

    [HttpPost("asset-templates")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<InventoryAssetTemplateDto>> CreateAssetTemplate([FromBody] InventoryAssetTemplateDto dto, CancellationToken ct)
    {
        if (dto.Validate() is { } error) return Invalid(error);
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();
        var organizationId = TargetOrganization(dto.OrganizationId);
        var slug = NonSlug().Replace(dto.Name.Trim().ToLowerInvariant(), "-").Trim('-');
        var key = PartsCatalogueRules.Trimmed(dto.Id) ?? $"tmpl-{(slug.Length > 100 ? slug[..100] : slug)}-{Guid.NewGuid().ToString("N")[..4]}";
        if (await KeyTakenAsync(_db.InventoryAssetTemplates, key, organizationId, ct)) return Taken(key);
        if (await CheckParentAsync(key, PartsCatalogueRules.Trimmed(dto.ExtendsTemplateId), ct) is { } parentError) return Invalid(parentError);

        var template = new InventoryAssetTemplate { OrganizationId = organizationId, Key = key };
        dto.ApplyTo(template, partial: false);
        _db.InventoryAssetTemplates.Add(template);
        await _db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(GetAssetTemplate), new { id = key }, InventoryAssetTemplateDto.From(template));
    }

    /// <summary>
    /// Updates the given fields (omitted ones stay; <c>fixedFields</c> is merged key by key; an empty
    /// <c>extendsTemplateId</c> removes the parent).
    /// </summary>
    [HttpPatch("asset-templates/{id}")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<InventoryAssetTemplateDto>> UpdateAssetTemplate(string id, [FromBody] InventoryAssetTemplateDto dto, CancellationToken ct)
    {
        dto.Id = null;
        if (dto.Validate(partial: true) is { } error) return Invalid(error);
        var template = await FindAsync(_db.InventoryAssetTemplates, id, ct);
        if (template == null) return NotFound();
        if (!MayWrite(template.OrganizationId)) return SharedEntry();
        if (dto.ExtendsTemplateId != null && await CheckParentAsync(template.Key, PartsCatalogueRules.Trimmed(dto.ExtendsTemplateId), ct) is { } parentError)
            return Invalid(parentError);

        dto.ApplyTo(template, partial: true);
        template.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return InventoryAssetTemplateDto.From(template);
    }

    /// <summary>
    /// Deletes a template no other template extends (409 otherwise). Parts instantiated from it live in the BFF,
    /// which checks them before calling.
    /// </summary>
    [HttpDelete("asset-templates/{id}")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<IActionResult> DeleteAssetTemplate(string id, CancellationToken ct)
    {
        var template = await FindAsync(_db.InventoryAssetTemplates, id, ct);
        if (template == null) return NotFound();
        if (!MayWrite(template.OrganizationId)) return SharedEntry();
        var organizationId = template.OrganizationId;
        var children = await _db.InventoryAssetTemplates.IgnoreQueryFilters()
            .Where(t => t.ExtendsTemplateKey == template.Key && t.Id != template.Id && (organizationId == null || t.OrganizationId == organizationId))
            .Select(t => t.Name).ToListAsync(ct);
        if (children.Count > 0)
            return Conflict(new ApiError(ErrorCode.InvalidInput, $"Template '{template.Name}' is extended by {children.Count} template(s)" +
                (Scope == null || organizationId != null ? $": {string.Join(", ", children)}." : ".")));
        _db.InventoryAssetTemplates.Remove(template);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    /// <summary>
    /// Reserves the next instance number of a template: one atomic <c>UPDATE ... RETURNING</c> increments
    /// <c>sequentialCounter</c>, so concurrent callers (log part, serialize on use, other backend instances)
    /// never get the same number. Returns the formatted identifier and the reserved number. A reserved
    /// number that ends up unused leaves a gap. Tenants may number instances of shared templates; the
    /// counter of a shared template is shared by every organization using it.
    /// </summary>
    [HttpPost("asset-templates/{id}/next-identifier")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<AssetTemplateNextIdentifierDto>> NextAssetIdentifier(string id, CancellationToken ct)
    {
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();
        var template = await FindAsync(_db.InventoryAssetTemplates.AsNoTracking(), id, ct);
        if (template == null) return NotFound();

        int counter;
        if (_db.Database.IsRelational())
        {
            var entity = _db.Model.FindEntityType(typeof(InventoryAssetTemplate))!;
            var table = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
            string Column(string property) => entity.FindProperty(property)!.GetColumnName(table)!;
            var qualified = table.Schema == null ? $"\"{table.Name}\"" : $"\"{table.Schema}\".\"{table.Name}\"";
            var counterColumn = Column(nameof(InventoryAssetTemplate.SequentialCounter));
            var sql = $"UPDATE {qualified} SET \"{counterColumn}\" = \"{counterColumn}\" + 1, \"{Column(nameof(InventoryAssetTemplate.UpdatedAt))}\" = {{1}} " +
                      $"WHERE \"{Column(nameof(InventoryAssetTemplate.Id))}\" = {{0}} RETURNING \"{counterColumn}\" AS \"Value\"";
            var rows = await _db.Database.SqlQueryRaw<int>(sql, template.Id, DateTimeOffset.UtcNow).ToListAsync(ct);
            if (rows.Count == 0) return NotFound();
            counter = rows[0];
        }
        else
        {
            // In-memory provider (tests): no concurrent writers across contexts to guard against.
            var tracked = await _db.InventoryAssetTemplates.SingleAsync(t => t.Id == template.Id, ct);
            counter = ++tracked.SequentialCounter;
            tracked.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }

        return new AssetTemplateNextIdentifierDto { Identifier = AssetTemplateNextIdentifierDto.Format(template.IdentifierPattern, counter), Counter = counter };
    }

    // ------------------------------------------------------------------ spare-part policies

    /// <summary>
    /// Spare-part policies, optionally of one machine or part, with the calculated fields and, for parts that are
    /// backend inventory items visible to the caller, stock and coverage.
    /// </summary>
    [HttpGet("spare-part-policies")]
    public async Task<ActionResult<List<SparePartPolicyDto>>> ListSparePartPolicies([FromQuery] string? machineId, [FromQuery] string? partId, CancellationToken ct)
    {
        var query = _db.SparePartPolicies.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(machineId)) query = query.Where(p => p.MachineId == machineId.Trim());
        if (!string.IsNullOrWhiteSpace(partId)) query = query.Where(p => p.PartId == partId.Trim());
        var policies = await query.OrderBy(p => p.MachineId).ThenBy(p => p.Key).ToListAsync(ct);
        return await WithCoverageAsync(policies, ct);
    }

    [HttpGet("spare-part-policies/{id}")]
    public async Task<ActionResult<SparePartPolicyDto>> GetSparePartPolicy(string id, CancellationToken ct) =>
        await FindAsync(_db.SparePartPolicies.AsNoTracking(), id, ct) is { } p ? (await WithCoverageAsync(new List<SparePartPolicy> { p }, ct))[0] : NotFound();

    /// <summary>Maps policies to DTOs with stock from the tenant-filtered inventory items their part ids name.</summary>
    private async Task<List<SparePartPolicyDto>> WithCoverageAsync(List<SparePartPolicy> policies, CancellationToken ct)
    {
        var ids = policies.SelectMany(p => p.AlternatePartIds.Append(p.PartId))
            .Select(id => Guid.TryParse(id, out var guid) ? guid : (Guid?)null).OfType<Guid>().Distinct().ToList();
        var items = ids.Count == 0
            ? new Dictionary<Guid, int>()
            : await _db.InventoryItems.AsNoTracking().Where(i => ids.Contains(i.Id))
                .Select(i => new { i.Id, Spares = i.EquipmentStatus == "InStorage" ? (i.IsStockItem ? i.StockQuantity ?? 0 : 1) : 0 })
                .ToDictionaryAsync(i => i.Id, i => i.Spares, ct);
        int? SparesOf(string id) => Guid.TryParse(id, out var guid) && items.TryGetValue(guid, out var spares) ? spares : null;
        return policies.Select(p => SparePartPolicyDto.From(p).WithCoverage(SparesOf)).ToList();
    }

    [HttpPost("spare-part-policies")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<SparePartPolicyDto>> CreateSparePartPolicy([FromBody] SparePartPolicyDto dto, CancellationToken ct)
    {
        if (dto.Validate() is { } error) return Invalid(error);
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();
        var organizationId = TargetOrganization(dto.OrganizationId);
        var key = PartsCatalogueRules.Trimmed(dto.Id) ?? PartsCatalogueRules.NewKey("sp");
        if (await KeyTakenAsync(_db.SparePartPolicies, key, organizationId, ct)) return Taken(key);

        var policy = new SparePartPolicy { OrganizationId = organizationId, Key = key };
        dto.ApplyTo(policy);
        _db.SparePartPolicies.Add(policy);
        await _db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(GetSparePartPolicy), new { id = key }, SparePartPolicyDto.From(policy));
    }

    /// <summary>Replaces the policy's fields (the id stays).</summary>
    [HttpPut("spare-part-policies/{id}")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<SparePartPolicyDto>> UpdateSparePartPolicy(string id, [FromBody] SparePartPolicyDto dto, CancellationToken ct)
    {
        dto.Id = null;
        if (dto.Validate() is { } error) return Invalid(error);
        var policy = await FindAsync(_db.SparePartPolicies, id, ct);
        if (policy == null) return NotFound();
        if (!MayWrite(policy.OrganizationId)) return SharedEntry();
        dto.ApplyTo(policy);
        policy.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return SparePartPolicyDto.From(policy);
    }

    [HttpDelete("spare-part-policies/{id}")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<IActionResult> DeleteSparePartPolicy(string id, CancellationToken ct)
    {
        var policy = await FindAsync(_db.SparePartPolicies, id, ct);
        if (policy == null) return NotFound();
        if (!MayWrite(policy.OrganizationId)) return SharedEntry();
        _db.SparePartPolicies.Remove(policy);
        await _db.SaveChangesAsync(ct);
        return NoContent();
    }

    // ------------------------------------------------------------------ import

    /// <summary>
    /// Creates or updates catalogue entries by id within the target organization (the caller's; platform
    /// administrators choose with <c>organizationId</c>, none = shared). Accepts the BFF's former seed: its suppliers
    /// and the <c>templates</c> / <c>sparePartsPolicies</c> arrays of <c>fixtures/canonical_inventory_dataset.json</c>.
    /// Invalid entries (and templates whose parent is neither imported nor visible) are reported, not fatal; an
    /// import that would clash with a shared entry's id is rejected per entry.
    /// </summary>
    [HttpPost("import")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<PartsCatalogueImportResultDto>> Import([FromBody] PartsCatalogueImportDto body, [FromQuery] string? organizationId, CancellationToken ct)
    {
        if (body == null || (body.Suppliers?.Count ?? 0) + (body.Templates?.Count ?? 0) + (body.SparePartsPolicies?.Count ?? 0) == 0)
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "Nothing to import."));
        if (body.Suppliers?.Count > PartsCatalogueRules.MaxImportCount || body.Templates?.Count > PartsCatalogueRules.MaxImportCount
            || body.SparePartsPolicies?.Count > PartsCatalogueRules.MaxImportCount)
            return Invalid($"At most {PartsCatalogueRules.MaxImportCount} entries per section.");
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();
        var target = TargetOrganization(organizationId);
        var rejected = new List<string>();
        var now = DateTimeOffset.UtcNow;

        var suppliers = await UpsertAsync(_db.InventorySuppliers, body.Suppliers, target, "supplier", "supp", d => d.Id, d => d.Validate(),
            (d, e) => d.ApplyTo(e), rejected, now, ct);

        // Templates: a parent must be imported here or already visible to the target organization.
        var templateDtos = body.Templates ?? new List<InventoryAssetTemplateDto>();
        var knownKeys = (await _db.InventoryAssetTemplates.IgnoreQueryFilters().Where(t => t.OrganizationId == null || t.OrganizationId == target)
            .Select(t => t.Key).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        knownKeys.UnionWith(templateDtos.Select(d => PartsCatalogueRules.Trimmed(d.Id)).OfType<string>());
        var orphans = templateDtos.Where(d => PartsCatalogueRules.Trimmed(d.ExtendsTemplateId) is { } parent && !knownKeys.Contains(parent)).ToList();
        rejected.AddRange(orphans.Select(d => $"template {d.Id}: parent template '{d.ExtendsTemplateId}' does not exist."));
        var templates = await UpsertAsync(_db.InventoryAssetTemplates, templateDtos.Except(orphans).ToList(), target, "template", "tmpl", d => d.Id,
            d => d.Validate(), (d, e) => d.ApplyTo(e, partial: false), rejected, now, ct);

        var policies = await UpsertAsync(_db.SparePartPolicies, body.SparePartsPolicies, target, "spare-part policy", "sp", d => d.Id,
            d => d.Validate(), (d, e) => d.ApplyTo(e), rejected, now, ct);

        await _db.SaveChangesAsync(ct);
        return Ok(new PartsCatalogueImportResultDto(suppliers, templates, policies, rejected));
    }

    private async Task<PartsCatalogueImportCountsDto> UpsertAsync<TEntity, TDto>(DbSet<TEntity> set, List<TDto>? dtos, string? target,
        string section, string keyPrefix, Func<TDto, string?> keyOf, Func<TDto, string?> validate, Action<TDto, TEntity> apply,
        List<string> rejected, DateTimeOffset now, CancellationToken ct)
        where TEntity : class, ITenantCatalogueEntry, new()
    {
        if (dtos == null || dtos.Count == 0) return new PartsCatalogueImportCountsDto(0, 0);
        var existing = await set.IgnoreQueryFilters().Where(e => e.OrganizationId == target).ToDictionaryAsync(e => e.Key, StringComparer.Ordinal, ct);
        // Shared keys a tenant import must not shadow (another organization's keys are not consulted).
        var shared = target == null
            ? new HashSet<string>(StringComparer.Ordinal)
            : (await set.IgnoreQueryFilters().Where(e => e.OrganizationId == null).Select(e => e.Key).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        int created = 0, updated = 0;
        foreach (var dto in dtos)
        {
            if (dto == null) continue;
            if (validate(dto) is { } error)
            {
                rejected.Add($"{section} {keyOf(dto)}: {error}");
                continue;
            }
            var key = PartsCatalogueRules.Trimmed(keyOf(dto)) ?? PartsCatalogueRules.NewKey(keyPrefix);
            if (shared.Contains(key))
            {
                rejected.Add($"{section} {key}: a shared entry has this id.");
                continue;
            }
            if (!existing.TryGetValue(key, out var entity))
            {
                entity = new TEntity { OrganizationId = target, Key = key };
                set.Add(entity);
                existing[key] = entity;
                created++;
            }
            else
            {
                updated++;
            }
            apply(dto, entity);
            entity.UpdatedAt = now;
        }
        return new PartsCatalogueImportCountsDto(created, updated);
    }
}
