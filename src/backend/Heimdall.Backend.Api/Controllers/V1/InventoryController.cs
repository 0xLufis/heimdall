using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Caching;
using Heimdall.Contracts.Inventory;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Controller for managing the unified inventory components with multi-tier Redis caching.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Inventory)]
public class InventoryController : ControllerBase
{
    private readonly IAssetRepository _assetRepository;
    private readonly IControllerRepository _controllerRepository;
    private readonly ICacheService _cache;
    private readonly IInventoryStockService? _stock;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;

    public InventoryController(
        IAssetRepository assetRepository,
        IControllerRepository controllerRepository,
        ICacheService cache,
        IDbContextFactory<AppDbContext>? dbContextFactory = null,
        IInventoryStockService? stock = null,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null)
    {
        _assetRepository = assetRepository;
        _controllerRepository = controllerRepository;
        _cache = cache;
        _stock = stock;
        _hub = hub;
    }

    /// <summary>Hub <c>source</c> values of item changes (agent reports keep their MQTT_* sources and send no ids).</summary>
    public static class InventoryChangeSources
    {
        public const string Created = "InventoryCreated";
        public const string Changed = "InventoryChanged";
        public const string Deleted = "InventoryDeleted";
        public const string Imported = "InventoryImported";
    }

    /// <summary>
    /// Tells the item's organisation (and platform administrators) which items changed, so a client
    /// showing a window of the registry refetches only when one of them is in it (or the counts moved).
    /// </summary>
    private async Task NotifyItemsChangedAsync(string source, string? organizationId, params Guid[] itemIds)
    {
        if (_hub == null || itemIds.Length == 0) return;
        await MaintenanceHubGroups.ForOrganization(_hub.Clients, organizationId).InventoryUpdated(source, string.Empty, string.Empty, itemIds);
    }

    private string CallerName =>
        User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
        ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
        ?? "unknown";


    /// <summary>
    /// Inventory rows are tenant-filtered, so their cached results are kept per tenant scope.
    /// With shared keys one tenant was served another tenant's (or a platform administrator's
    /// unfiltered) cached list.
    /// </summary>
    private Task<string> ScopedAsync(string key) => _cache.TenantKeyAsync(HttpContext, CacheKeyFactory.Inventory.Namespace, key);

    /// <summary>Key for data that is not tenant-filtered (teams, manufacturers, suppliers).</summary>
    private Task<string> SharedAsync(string key) => _cache.NamespacedKeyAsync(CacheKeyFactory.Inventory.Namespace, key);

    [HttpGet]
    public async Task<ActionResult<IEnumerable<BaseInventoryItem>>> GetInventory()
    {
        var tree = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Tree), () => _assetRepository.GetInventoryTreeAsync(), TimeSpan.FromMinutes(10));
        return Ok(tree);
    }

    [HttpGet("machines")]
    public async Task<ActionResult<IEnumerable<Machine>>> GetMachines()
    {
        var machines = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Machines), () => _assetRepository.GetMachinesAsync(), TimeSpan.FromMinutes(10));
        return Ok(machines);
    }

    [HttpGet("teams")]
    public async Task<ActionResult<IEnumerable<ResponsibleTeam>>> GetTeams()
    {
        var teams = await _cache.GetOrSetAsync(await SharedAsync(CacheKeyFactory.Inventory.Teams), () => _assetRepository.GetTeamsAsync(), TimeSpan.FromHours(1));
        return Ok(teams);
    }

    [HttpGet("manufacturers")]
    public async Task<ActionResult<IEnumerable<Manufacturer>>> GetManufacturers()
    {
        var manufacturers = await _cache.GetOrSetAsync(await SharedAsync(CacheKeyFactory.Inventory.Manufacturers), () => _assetRepository.GetManufacturersAsync(), TimeSpan.FromHours(1));
        return Ok(manufacturers);
    }

    [HttpGet("suppliers")]
    public async Task<ActionResult<IEnumerable<Supplier>>> GetSuppliers()
    {
        var suppliers = await _cache.GetOrSetAsync(await SharedAsync(CacheKeyFactory.Inventory.Suppliers), () => _assetRepository.GetSuppliersAsync(), TimeSpan.FromHours(1));
        return Ok(suppliers);
    }

    [HttpGet("client-pcs")]
    public async Task<ActionResult<IEnumerable<ClientPc>>> GetClientPcs()
    {
        var pcs = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.ClientPcs), () => _assetRepository.GetClientPcsAsync(), TimeSpan.FromMinutes(2));
        return Ok(pcs);
    }

    [HttpGet("keys")]
    public async Task<ActionResult<IEnumerable<string>>> GetAvailableKeys()
    {
        var keys = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.MetadataKeys), () => _assetRepository.GetSearchKeysAsync(), TimeSpan.FromHours(1));
        return Ok(keys);
    }

    [HttpGet("search")]
    public async Task<ActionResult<IEnumerable<SearchResultDto>>> Search([FromQuery] string query)
    {
        var items = await _assetRepository.SearchAsync(query, 50);
        var results = items.Select(i => new SearchResultDto
        {
            Id = i.Id,
            Name = i.Name,
            DisplayName = i.DisplayName,
            ItemType = i.GetType().Name,
            TypeLabel = i.GetType().Name,
            ManufacturerName = i.Manufacturer?.Name
        }).ToList();

        return Ok(results);
    }

    [HttpGet("parts")]
    public async Task<ActionResult<IEnumerable<BaseInventoryItem>>> GetParts()
    {
        var parts = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Parts), () => _assetRepository.GetPartsAsync(), TimeSpan.FromMinutes(10));
        return Ok(parts);
    }

    /// <summary>
    /// One page of the parts registry (every item except stations), filtered, sorted and counted in the
    /// database: <c>limit</c> (1-500, default 100), keyset <c>cursor</c>, <c>sort</c>
    /// (identifier|name|manufacturer|location|stock|price) and <c>dir</c>, <c>q</c>, <c>category</c>,
    /// <c>trackingType</c>, <c>stockAlert</c>, <c>condition</c>, <c>operationalState</c>. Rollups count the
    /// filter without the tracking-type and stock-alert facets; KPIs cover the whole registry. Not cached:
    /// each page is one indexed query, and a cached page would outlive the hub's change events.
    /// </summary>
    [HttpGet("registry")]
    public async Task<ActionResult<InventoryRegistryPageDto>> GetRegistry(
        [FromQuery] InventoryRegistryQuery query,
        [FromServices] Heimdall.Backend.Api.Services.Inventory.IInventoryRegistryService registry,
        CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await registry.GetPageAsync(query, cancellationToken));
        }
        catch (Heimdall.Backend.Api.Services.Inventory.InventoryRegistryQueryException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
    }

    [HttpGet("stock")]
    public async Task<ActionResult<IEnumerable<BaseInventoryItem>>> GetStock()
    {
        var stock = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Stock), () => _assetRepository.GetStockAsync(), TimeSpan.FromMinutes(10));
        return Ok(stock);
    }

    [HttpGet("station-tree/{id}")]
    public async Task<ActionResult<StationComponentTreeDto>> GetStationTree(string id)
    {
        var tree = await _assetRepository.GetStationComponentTreeAsync(id);
        if (tree == null) return NotFound();
        return Ok(tree);
    }

    [NonAction]
    public Task<ActionResult<StationComponentTreeDto>> GetStationTree(Guid id)
        => GetStationTree(id.ToString());

    /// <summary>
    /// Server-side filtered, sorted, paginated inventory search with global KPIs.
    /// </summary>
    [HttpGet("filter")]
    public async Task<ActionResult<InventoryFilterResultDto>> FilterInventoryGet([FromQuery] InventoryFilterRequest request, CancellationToken cancellationToken)
    {
        var cacheKey = $"{request.Query}:{request.Type}:{request.Classification}:{request.EquipmentStatus}:{request.Technology}:{request.StorageLocation}:{request.ManufacturerId}:{request.TeamId}:{request.SortBy}:{request.SortOrder}:{request.Page}:{request.PageSize}";
        var result = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Filter(cacheKey)), () => _assetRepository.FilterInventoryAsync(request, cancellationToken), TimeSpan.FromSeconds(30));
        return Ok(result);
    }

    /// <summary>
    /// Server-side filtered, sorted, paginated inventory search with global KPIs (POST payload support).
    /// </summary>
    [HttpPost("filter")]
    public async Task<ActionResult<InventoryFilterResultDto>> FilterInventoryPost([FromBody] InventoryFilterRequest request, CancellationToken cancellationToken)
    {
        var cacheKey = $"{request.Query}:{request.Type}:{request.Classification}:{request.EquipmentStatus}:{request.Technology}:{request.StorageLocation}:{request.ManufacturerId}:{request.TeamId}:{request.SortBy}:{request.SortOrder}:{request.Page}:{request.PageSize}";
        var result = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Filter(cacheKey)), () => _assetRepository.FilterInventoryAsync(request, cancellationToken), TimeSpan.FromSeconds(30));
        return Ok(result);
    }

    /// <summary>
    /// Creates an inventory item from its JSON (<c>itemType</c> picks the class). Only the intake fields are
    /// taken from the body (<see cref="InventoryItemCreateDto"/>); everything else (children, installation links,
    /// navigation objects, metadata, external id, equipment status) is ignored. <c>templateId</c> links the
    /// catalogue template the part is logged from: its key or <c>uuid</c>, visible to the caller and shared or
    /// of the item's organisation (400 otherwise). <c>manufacturerId</c> / <c>supplierId</c> must name existing
    /// rows (400 otherwise). A tenant caller's item belongs to its organisation. A bulk item's opening
    /// quantity is booked in the stock ledger.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<BaseInventoryItem>> CreateItem([FromBody] JsonElement rawItem,
        [FromServices] IAssetTemplateNumbering? templates = null, CancellationToken cancellationToken = default)
    {
        if (rawItem.ValueKind != JsonValueKind.Object || !rawItem.TryGetProperty("itemType", out _))
        {
            return BadRequest("Missing itemType field.");
        }

        // templateId names a template by key or uuid; resolved below instead of being bound as a GUID.
        string? templateRef = null;
        if (System.Text.Json.Nodes.JsonNode.Parse(rawItem.GetRawText()) is System.Text.Json.Nodes.JsonObject body && body.Remove("templateId", out var templateNode) && templateNode != null)
        {
            if (templateNode.GetValueKind() != JsonValueKind.String) return BadRequest("templateId must be a template key or uuid.");
            templateRef = templateNode.GetValue<string>().Trim();
            rawItem = JsonSerializer.SerializeToElement(body);
        }

        InventoryItemCreateDto? posted;
        try
        {
            posted = rawItem.Deserialize<InventoryItemCreateDto>(new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }
        catch (JsonException)
        {
            return BadRequest("Invalid payload.");
        }
        if (posted == null) return BadRequest("Invalid payload.");

        BaseInventoryItem item;
        switch (posted.ItemType)
        {
            case nameof(HardwareComponent): item = new HardwareComponent(); break;
            case nameof(SoftwareAsset): item = new SoftwareAsset(); break;
            case nameof(SoftwareComponent): item = new SoftwareComponent(); break;
            case nameof(PcHardware): item = new PcHardware(); break;
            case nameof(Machine): return BadRequest("Machines are managed via /api/v1/Machine endpoints.");
            default: return BadRequest($"Unsupported itemType: {posted.ItemType}");
        }

        if (posted.StockQuantity < 0) return BadRequest("stockQuantity cannot be negative.");
        if (posted.MinStockThreshold < 0) return BadRequest("minStockThreshold cannot be negative.");
        if (posted.CostInHUF < 0) return BadRequest("costInHUF cannot be negative.");

        FillFromIntake(item, posted);
        var condition = InventoryConditions.Normalize(posted.Condition ?? InventoryConditions.New);
        if (condition == null) return BadRequest($"condition must be one of {string.Join(", ", InventoryConditions.All)}.");
        item.Condition = condition;

        // Manufacturers and suppliers are shared reference data; an unknown id would fail the insert.
        if (item.ManufacturerId is Guid manufacturerId && !await _assetRepository.ManufacturerExistsAsync(manufacturerId))
        {
            return BadRequest($"Manufacturer '{manufacturerId}' was not found.");
        }
        if (item.SupplierId is Guid supplierId && !await _assetRepository.SupplierExistsAsync(supplierId))
        {
            return BadRequest($"Supplier '{supplierId}' was not found.");
        }

        // A tenant caller's item belongs to its organisation whatever the body says; a tenant user without an
        // organisation cannot create items (it would otherwise choose any organisation, or a global row).
        // Only an unscoped (platform) caller chooses the organisation, or none for a global row.
        var scope = Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext);
        if (scope == Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Your account has no organisation; inventory items cannot be created for it."));
        }
        item.OrganizationId = scope ?? (string.IsNullOrWhiteSpace(posted.OrganizationId) ? null : posted.OrganizationId.Trim());
        if (!string.IsNullOrEmpty(templateRef))
        {
            var template = templates == null ? null : await templates.FindAsync(templateRef, cancellationToken);
            if (template == null) return BadRequest($"Asset template '{templateRef}' was not found.");
            if (template.OrganizationId != null && template.OrganizationId != item.OrganizationId)
            {
                return BadRequest($"Asset template '{templateRef}' belongs to another organisation than the item.");
            }
            item.TemplateId = template.Id;
        }
        if (item.IsStockItem && item.StockQuantity > 0 && _stock != null)
        {
            // The opening quantity is a movement like any other: booked in the ledger, saved with the item.
            _stock.RecordAdjustment(item, 0, new InventoryUsageContext(CallerName, Notes: "Opening stock on intake"));
        }
        var created = await _assetRepository.CreateAsync(item);

        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        await NotifyItemsChangedAsync(InventoryChangeSources.Created, created.OrganizationId, created.Id);

        return CreatedAtAction(nameof(GetInventory), new { id = created.Id }, created);
    }

    /// <summary>
    /// Sets the intake fields of the new <paramref name="item"/> from <paramref name="posted"/>: name, display
    /// name, serial number, storage location, technology, the bulk-stock fields (quantity and minimum for a
    /// bulk item only), cost and the manufacturer / supplier ids; plus a new id, the timestamps and equipment
    /// status <c>InStorage</c>. Organisation, template and condition are set by the caller.
    /// </summary>
    /// <remarks>
    /// SECURITY: the body is bound to <see cref="InventoryItemCreateDto"/>, not to the entity, so nested
    /// children, parent / machine / client PC links into another tenant, manufacturer / supplier / team
    /// objects, metadata and the external id cannot reach the context (EF would insert or link them).
    /// </remarks>
    private static void FillFromIntake(BaseInventoryItem item, InventoryItemCreateDto posted)
    {
        var now = DateTimeOffset.UtcNow;
        item.Id = Guid.NewGuid();
        item.Name = posted.Name ?? string.Empty;
        item.DisplayName = posted.DisplayName;
        item.SerialNumber = posted.SerialNumber;
        item.StorageLocation = posted.StorageLocation;
        item.Technology = posted.Technology;
        item.IsStockItem = posted.IsStockItem;
        item.StockQuantity = posted.IsStockItem ? posted.StockQuantity : null;
        item.MinStockThreshold = posted.IsStockItem ? posted.MinStockThreshold : null;
        item.CostInHUF = posted.CostInHUF;
        item.ManufacturerId = posted.ManufacturerId;
        item.SupplierId = posted.SupplierId;
        item.EquipmentStatus = InventoryEquipmentStatuses.InStorage;
        item.CreatedAt = item.UpdatedAt = now;
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<BaseInventoryItem>> GetItem(Guid id)
    {
        var item = await _cache.GetOrSetAsync(await ScopedAsync(CacheKeyFactory.Inventory.Item(id)), () => _assetRepository.GetByIdAsync(id), TimeSpan.FromMinutes(5));
        if (item == null) return NotFound();
        return Ok(item);
    }

    [HttpPut("{id}")]
    [HttpPut("components/{id}")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<BaseInventoryItem>> UpdateItem(Guid id, [FromBody] JsonElement rawItem)
    {
        var existing = await _assetRepository.GetByIdAsync(id);
        if (existing == null) return NotFound();
        // Global (organisation-less) items are read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext), existing.OrganizationId);
        var platformScope = Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext) == null;

        if (rawItem.TryGetProperty("name", out var nameProp) && nameProp.GetString() is string name && !string.IsNullOrWhiteSpace(name))
        {
            existing.Name = name;
        }
        if (rawItem.TryGetProperty("displayName", out var dispProp))
        {
            existing.DisplayName = dispProp.GetString();
        }
        var previousQuantity = existing.StockQuantity ?? 0;
        bool quantityChanged = false;
        if ((rawItem.TryGetProperty("quantity", out var qtyProp) || rawItem.TryGetProperty("stockQuantity", out qtyProp)) && qtyProp.TryGetInt32(out var qty))
        {
            if (qty < 0) return BadRequest("stockQuantity cannot be negative.");
            quantityChanged = existing.StockQuantity != qty;
            existing.StockQuantity = qty;
        }
        if ((rawItem.TryGetProperty("minStockThreshold", out var minProp) || rawItem.TryGetProperty("minQuantity", out minProp)))
        {
            if (minProp.ValueKind == JsonValueKind.Null) existing.MinStockThreshold = null;
            else if (minProp.TryGetInt32(out var min) && min >= 0) existing.MinStockThreshold = min;
            else return BadRequest("minStockThreshold must be a non-negative integer or null.");
        }
        if (rawItem.TryGetProperty("manufacturerId", out var manufacturerIdProp) || rawItem.TryGetProperty("manufacturer", out manufacturerIdProp))
        {
            // An id, a name (created when unknown, like on intake) or null to clear.
            var manufacturer = manufacturerIdProp.ValueKind switch
            {
                JsonValueKind.Null => null,
                JsonValueKind.String => manufacturerIdProp.GetString(),
                JsonValueKind.Object when manufacturerIdProp.TryGetProperty("id", out var mid) && mid.ValueKind == JsonValueKind.String => mid.GetString(),
                JsonValueKind.Object when manufacturerIdProp.TryGetProperty("name", out var mname) && mname.ValueKind == JsonValueKind.String => mname.GetString(),
                _ => null
            };
            // Manufacturers are shared by every organisation: a tenant picks an existing one, only the platform
            // scope adds one by name (review r9 A-5).
            if (!string.IsNullOrWhiteSpace(manufacturer) && !platformScope
                && !(await _assetRepository.GetManufacturersAsync()).Any(m => SameReference(m.Id, m.Name, manufacturer)))
            {
                return BadRequest($"Unknown manufacturer '{manufacturer.Trim()}': choose an existing one (new manufacturers are added by platform administrators).");
            }
            existing.ManufacturerId = string.IsNullOrWhiteSpace(manufacturer) ? null : (await _assetRepository.GetOrCreateManufacturerAsync(manufacturer.Trim())).Id;
        }
        if (rawItem.TryGetProperty("supplierId", out var supplierProp) && (supplierProp.ValueKind is JsonValueKind.String or JsonValueKind.Null))
        {
            var supplier = supplierProp.GetString();
            if (!string.IsNullOrWhiteSpace(supplier) && !platformScope
                && !(await _assetRepository.GetSuppliersAsync()).Any(x => SameReference(x.Id, x.Name, supplier)))
            {
                return BadRequest($"Unknown supplier '{supplier.Trim()}': choose an existing one (new suppliers are added by platform administrators).");
            }
            existing.SupplierId = string.IsNullOrWhiteSpace(supplier) ? null : (await _assetRepository.GetOrCreateSupplierAsync(supplier.Trim())).Id;
        }
        if (rawItem.TryGetProperty("condition", out var conditionProp))
        {
            var condition = InventoryConditions.Normalize(conditionProp.GetString());
            if (condition == null) return BadRequest($"condition must be one of {string.Join(", ", InventoryConditions.All)}.");
            existing.Condition = condition;
        }
        if (rawItem.TryGetProperty("costInHUF", out var costProp))
        {
            existing.CostInHUF = costProp.ValueKind == JsonValueKind.Null ? null : costProp.TryGetDecimal(out var cost) && cost >= 0 ? cost : existing.CostInHUF;
        }
        if (rawItem.TryGetProperty("storageLocation", out var locProp))
        {
            existing.StorageLocation = locProp.GetString();
        }
        if (rawItem.TryGetProperty("serialNumber", out var snProp))
        {
            existing.SerialNumber = snProp.GetString();
        }
        if (rawItem.TryGetProperty("technology", out var techProp))
        {
            existing.Technology = techProp.GetString();
        }

        existing.UpdatedAt = DateTimeOffset.UtcNow;
        if (quantityChanged && _stock != null)
        {
            // An absolute correction: recorded in the usage ledger, saved together with the item.
            _stock.RecordAdjustment(existing, previousQuantity, new InventoryUsageContext(CallerName, Notes: "Stock corrected via PUT"));
        }
        await _assetRepository.UpdateAsync(existing);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        await NotifyItemsChangedAsync(InventoryChangeSources.Changed, existing.OrganizationId, existing.Id);

        return Ok(existing);
    }

    /// <summary>Whether <paramref name="value"/> names the row with this id or (case-insensitively) this name.</summary>
    private static bool SameReference(Guid id, string name, string value)
    {
        var trimmed = value.Trim();
        return (Guid.TryParse(trimmed, out var asId) && asId == id) || string.Equals(name, trimmed, StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ machine import

    /// <summary>
    /// Imports machines and their component parts into the caller's organisation, idempotent by external
    /// id (machines per organisation, parts per machine): a repeated import updates instead of
    /// duplicating. A machine may instead name an existing machine by <c>machineId</c> (it adopts the
    /// external id; 404 when not in the organisation, 409 when it has a different one). <c>dryRun</c>
    /// returns the same result without writing. 400 lists every problem of an invalid request; nothing
    /// is written then.
    /// </summary>
    [HttpPost("machine-import")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<MachineImportResultDto>> ImportMachines(
        [FromBody] MachineImportRequestDto request,
        [FromServices] Heimdall.Backend.Api.Services.Inventory.IMachineImportService importer,
        CancellationToken cancellationToken)
    {
        var problems = importer.Validate(request);
        if (problems.Count > 0)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                "The machine import is invalid; nothing was imported.", string.Join("\n", problems)));
        }

        // The caller's organisation: the tenant scope, or a platform administrator's active organisation. Never a
        // made-up "default" one (review r9 A-9): a user without an organisation imports nothing (403), and a platform
        // administrator selects the organisation first (400).
        var scope = Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext);
        if (scope == Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Your account has no organisation; machines are imported into an organisation."));
        }
        var organizationId = scope ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.SessionOrganization(User);
        if (organizationId == null)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MissingRequiredField,
                "Select the organisation to import into (no active organisation)."));
        }
        MachineImportResultDto result;
        try
        {
            result = await importer.ImportAsync(request, organizationId, cancellationToken);
        }
        catch (Heimdall.Backend.Api.Services.Inventory.MachineImportTargetException ex)
        {
            return ex.Problem == Heimdall.Backend.Api.Services.Inventory.MachineImportTargetProblem.NotFound
                ? NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MachineNotFound, ex.Message))
                : Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity,
                    "The target machine has a different external id; nothing was imported.", ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                "The machine import conflicts with existing items; nothing was imported.", ex.Message));
        }

        if (!result.DryRun)
        {
            await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
            // An import touches many rows: no ids, every registry view refetches its window.
            if (_hub != null) await MaintenanceHubGroups.ForOrganization(_hub.Clients, organizationId).InventoryUpdated(InventoryChangeSources.Imported, string.Empty, string.Empty, null);
        }
        return Ok(result);
    }

    // ------------------------------------------------------------------ stock movements & ledger

    /// <summary>
    /// Takes stock out of a bulk item atomically (409 when there is not enough), or uses a serialized
    /// part (it becomes Used; installed in <c>machineId</c> when given, else consumed). Booked in the usage ledger.
    /// </summary>
    [HttpPost("{id}/use")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.ComponentManagement)]
    public Task<ActionResult<InventoryMovementResultDto>> Use(Guid id, [FromBody] InventoryMovementRequestDto request, CancellationToken cancellationToken) =>
        MoveAsync(stock => stock.ConsumeAsync(id, request.Quantity, request.ToContext(CallerName), cancellationToken), request, cancellationToken);

    /// <summary>Puts stock back into a bulk item.</summary>
    [HttpPost("{id}/restock")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.ComponentManagement)]
    public Task<ActionResult<InventoryMovementResultDto>> Restock(Guid id, [FromBody] InventoryMovementRequestDto request, CancellationToken cancellationToken) =>
        MoveAsync(stock => stock.RestockAsync(id, request.Quantity, request.ToContext(CallerName), cancellationToken), request, cancellationToken);

    /// <summary>
    /// Splits one unit off a bulk item into a new serialized part with <c>serialNumber</c>, named
    /// <c>name</c> / <c>displayName</c> when given (else the bulk item's), in one transaction.
    /// </summary>
    [HttpPost("{id}/serialize")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.ComponentManagement)]
    public Task<ActionResult<InventoryMovementResultDto>> Serialize(Guid id, [FromBody] InventoryMovementRequestDto request, CancellationToken cancellationToken) =>
        MoveAsync(stock => stock.SerializeAsync(id, new SerializedUnitRequest(request.SerialNumber ?? string.Empty, request.Name, request.DisplayName), request.ToContext(CallerName), cancellationToken), request, cancellationToken);

    /// <summary>Changes the lifecycle condition (Scrap / Obsolete also decommission unless a status is given).</summary>
    [HttpPost("{id}/lifecycle")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.ComponentManagement)]
    public Task<ActionResult<InventoryMovementResultDto>> ChangeLifecycle(Guid id, [FromBody] InventoryMovementRequestDto request, CancellationToken cancellationToken) =>
        MoveAsync(stock => stock.ChangeLifecycleAsync(id, request.Condition ?? string.Empty, request.EquipmentStatus, request.ToContext(CallerName), cancellationToken), request, cancellationToken);

    /// <summary>Usage ledger of one item, newest first.</summary>
    [HttpGet("{id}/usage")]
    public async Task<ActionResult<List<InventoryUsageRecord>>> GetItemUsage(Guid id, [FromQuery] int limit = 100, CancellationToken cancellationToken = default)
    {
        if (_stock == null) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (await _assetRepository.GetByIdAsync(id) == null) return NotFound();
        return Ok(await _stock.GetLedgerAsync(id, null, null, limit, cancellationToken));
    }

    /// <summary>Usage ledger of every visible item in [from, to), newest first.</summary>
    [HttpGet("usage")]
    public async Task<ActionResult<List<InventoryUsageRecord>>> GetUsage(
        [FromQuery] DateTimeOffset? from, [FromQuery] DateTimeOffset? to, [FromQuery] int limit = 200, CancellationToken cancellationToken = default)
    {
        if (_stock == null) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        return Ok(await _stock.GetLedgerAsync(null, from, to, limit, cancellationToken));
    }

    private async Task<ActionResult<InventoryMovementResultDto>> MoveAsync(
        Func<IInventoryStockService, Task<StockOperationResult>> operation, InventoryMovementRequestDto request, CancellationToken cancellationToken)
    {
        if (_stock == null) return StatusCode(StatusCodes.Status503ServiceUnavailable);
        if (request.MachineId is { } machineId && await _assetRepository.GetByIdAsync(machineId) is not Machine)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MachineNotFound, $"Machine {machineId} was not found."));
        }

        var result = await operation(_stock);
        switch (result.Status)
        {
            case StockOperationStatus.NotFound:
                return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.EntityNotFound, result.Message));
            case StockOperationStatus.InvalidRequest:
                return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, result.Message));
            case StockOperationStatus.InsufficientStock:
                return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, result.Message));
        }

        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        var changed = result.SerializedItem is { } unit ? new[] { result.Item!.Id, unit.Id } : new[] { result.Item!.Id };
        await NotifyItemsChangedAsync(result.SerializedItem != null ? InventoryChangeSources.Created : InventoryChangeSources.Changed, result.Item!.OrganizationId, changed);
        return Ok(new InventoryMovementResultDto { Item = result.Item!, Record = result.Record!, SerializedItem = result.SerializedItem });
    }

    /// <summary>Deletes an inventory item (a station included) and its stored files (a station's 3D model).</summary>
    [HttpDelete("{id}")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> DeleteItem(Guid id, [FromServices] Heimdall.Backend.Api.Services.Files.IFileStorageService? files = null)
    {
        var item = await _assetRepository.GetByIdAsync(id);
        if (item == null) return NotFound();
        // Global (organisation-less) items are read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext), item.OrganizationId);
        var organizationId = item.OrganizationId;
        var success = await _assetRepository.DeleteAsync(id);
        if (!success) return NotFound();
        if (files != null) await files.DeleteAllAsync(StoredFileKinds.StationModel, id);

        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        await NotifyItemsChangedAsync(InventoryChangeSources.Deleted, organizationId, id);
        return NoContent();
    }
}
