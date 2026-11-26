using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

/// <summary>Entity kinds the global search covers.</summary>
public static class SearchKinds
{
    public const string Stations = "stations";
    public const string Controllers = "controllers";
    public const string Tickets = "tickets";
    public const string Users = "users";
    public const string Inventory = "inventory";

    public static readonly IReadOnlyList<string> All = new[] { Stations, Controllers, Tickets, Users, Inventory };

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["stations"] = Stations,
        ["station"] = Stations,
        ["machines"] = Stations,
        ["machine"] = Stations,
        ["controllers"] = Controllers,
        ["controller"] = Controllers,
        ["clients"] = Controllers,
        ["nodes"] = Controllers,
        ["tickets"] = Tickets,
        ["ticket"] = Tickets,
        ["users"] = Users,
        ["user"] = Users,
        ["people"] = Users,
        ["inventory"] = Inventory,
        ["parts"] = Inventory,
        ["part"] = Inventory
    };

    /// <summary>Canonical kind for a name or alias, or null when it is unknown.</summary>
    public static string? Normalize(string? kind) =>
        kind != null && Aliases.TryGetValue(kind.Trim(), out var canonical) ? canonical : null;
}

public sealed class GlobalSearchQuery
{
    public string? Text { get; init; }

    /// <summary>Canonical kinds to search; null or empty means all of them.</summary>
    public IReadOnlyCollection<string>? Kinds { get; init; }

    /// <summary>Maximum hits per kind.</summary>
    public int Limit { get; init; } = GlobalSearchService.DefaultLimit;

    /// <summary>Hits to skip per kind (paging of "show all"); clamped to <see cref="GlobalSearchService.MaxOffset"/>.</summary>
    public int Offset { get; init; }

    /// <summary>Whether the caller may see the user directory (decided by the controller).</summary>
    public bool CanSearchUsers { get; init; }

    /// <summary>Restrictions of the inventory kind; with any set, the inventory kind also answers without text.</summary>
    public InventorySearchFilters? InventoryFilters { get; init; }
}

/// <summary>
/// Inventory filter tags of <c>GET api/v1/search?filters=</c>: values of one key are alternatives
/// (OR), different keys must all match (AND). Comparison is case-insensitive.
/// </summary>
public sealed class InventorySearchFilters
{
    /// <summary>Manufacturer names or ids.</summary>
    public List<string> Manufacturers { get; } = new();
    /// <summary>Equipment statuses (InStorage, InMachine, UnderRepair, ...).</summary>
    public List<string> Statuses { get; } = new();
    /// <summary>Item types: HardwareComponent, SoftwareAsset, SoftwareComponent, PcHardware.</summary>
    public List<string> ItemTypes { get; } = new();
    /// <summary>Lifecycle conditions (New, Used, ...).</summary>
    public List<string> Conditions { get; } = new();

    public const int MaxValues = 50;

    public bool IsEmpty => Manufacturers.Count == 0 && Statuses.Count == 0 && ItemTypes.Count == 0 && Conditions.Count == 0;

    /// <summary>
    /// Parses <c>key:value[|value...]</c> pairs separated by <c>,</c> or <c>;</c> (keys: manufacturer,
    /// status, itemType, condition). Null with <paramref name="error"/> on an unknown key.
    /// </summary>
    public static InventorySearchFilters? Parse(string? raw, out string? error)
    {
        error = null;
        var filters = new InventorySearchFilters();
        if (string.IsNullOrWhiteSpace(raw)) return filters;
        foreach (var pair in raw.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var colon = pair.IndexOf(':');
            if (colon <= 0) { error = $"Filter '{pair}' is not key:value."; return null; }
            var key = pair[..colon].Trim().ToLowerInvariant();
            var target = key switch
            {
                "manufacturer" or "manufacturers" => filters.Manufacturers,
                "status" or "equipmentstatus" => filters.Statuses,
                "itemtype" or "type" => filters.ItemTypes,
                "condition" => filters.Conditions,
                _ => null
            };
            if (target == null) { error = $"Unknown filter '{key}'. Valid: manufacturer, status, itemType, condition."; return null; }
            foreach (var value in pair[(colon + 1)..].Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (target.Count < MaxValues && !target.Contains(value, StringComparer.OrdinalIgnoreCase)) target.Add(value);
            }
        }
        return filters;
    }
}

public sealed class GlobalSearchOptions
{
    /// <summary>Literal matches fetched per kind before they are ranked.</summary>
    public int CandidateLimit { get; init; } = 200;

    /// <summary>
    /// Rows per kind that are checked for typo matches in memory. A kind with more rows needs
    /// pg_trgm to narrow the candidates in SQL first.
    /// </summary>
    public int TypoScanLimit { get; init; } = 2000;

    /// <summary>pg_trgm word-similarity threshold used to narrow typo candidates in SQL.</summary>
    public double TrigramThreshold { get; init; } = 0.3;

    /// <summary>Overrides the pg_trgm availability probe (tests).</summary>
    public bool? TrigramsAvailable { get; init; }

    /// <summary>
    /// Most stations a ticket-search token may resolve to by name. Up to this many, tickets are matched on
    /// their station id (the ticket predicate stays on one table, so trigram and btree indexes can serve it);
    /// beyond it the station name is matched through the join.
    /// </summary>
    public int TicketStationIdLimit { get; init; } = 500;
}

/// <summary>
/// Server-side search over stations, controllers, tickets, users and inventory.
///
/// Every query runs through the request-scoped <see cref="AppDbContext"/>, so the multi-tenant
/// global query filters apply: a caller only ever gets rows of the organization the context is
/// scoped to (plus organization-less rows), and platform administrators stay unscoped. Users
/// have no query filter (the table belongs to Better-Auth), so they are scoped here through
/// their organization memberships.
///
/// Matching: every query token must be contained in at least one searchable column
/// (case-insensitive substring, <c>ILIKE</c> on PostgreSQL). Candidates are ranked in memory by
/// <see cref="SearchRanker"/>. Only when a kind has no literal match at all, digit-free tokens
/// are matched with typo tolerance: by scanning the kind when it is small, or, for large
/// tables, by letting pg_trgm narrow the candidates first. Without pg_trgm the search still
/// works with plain <c>ILIKE</c>; only typo matching on large tables becomes partial.
/// </summary>
public sealed class GlobalSearchService : IGlobalSearchService
{
    public const int DefaultLimit = 6;
    public const int MaxLimit = 50;
    public const int MinQueryLength = 2;
    public const int MaxQueryLength = 200;

    /// <summary>
    /// Deepest page start. Paging ranks the literal matches of a kind in memory, so it reaches as far
    /// as the candidates fetched for ranking (<see cref="GlobalSearchOptions.CandidateLimit"/> or more).
    /// </summary>
    public const int MaxOffset = 500;

    private static readonly TimeSpan TrigramProbeLifetime = TimeSpan.FromMinutes(5);
    private static readonly ConcurrentDictionary<string, (bool Available, DateTime CheckedUtc)> TrigramProbes = new();

    private readonly AppDbContext _db;
    private readonly GlobalSearchOptions _options;
    private readonly bool _isNpgsql;
    private readonly MethodInfo _likeMethod;

    public GlobalSearchService(AppDbContext db, GlobalSearchOptions? options = null)
    {
        _db = db;
        _options = options ?? new GlobalSearchOptions();
        _isNpgsql = db.Database.IsNpgsql();

        // ILIKE is PostgreSQL-only; other providers (the in-memory test provider) match LIKE case-insensitively.
        var arguments = new[] { typeof(DbFunctions), typeof(string), typeof(string), typeof(string) };
        _likeMethod = _isNpgsql
            ? typeof(NpgsqlDbFunctionsExtensions).GetMethod(nameof(NpgsqlDbFunctionsExtensions.ILike), arguments)!
            : typeof(DbFunctionsExtensions).GetMethod(nameof(DbFunctionsExtensions.Like), arguments)!;
    }

    public async Task<GlobalSearchResponse> SearchAsync(GlobalSearchQuery query, CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        var text = (query.Text ?? string.Empty).Trim();
        text = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(text, MaxQueryLength);

        var requested = query.Kinds is { Count: > 0 } ? query.Kinds : SearchKinds.All;
        var kinds = SearchKinds.All
            .Where(kind => requested.Contains(kind) && (kind != SearchKinds.Users || query.CanSearchUsers))
            .ToList();

        var limit = Math.Clamp(query.Limit, 1, MaxLimit);
        var offset = Math.Clamp(query.Offset, 0, MaxOffset);
        var response = new GlobalSearchResponse { Query = text, Kinds = kinds, Limit = limit, Offset = offset };
        var tokens = SearchRanker.Tokenize(text);
        var inventoryFilters = query.InventoryFilters is { IsEmpty: false } f ? f : null;
        if ((text.Length < MinQueryLength || tokens.Length == 0) && inventoryFilters != null && kinds.Contains(SearchKinds.Inventory))
        {
            // Filter tags alone: the filtered inventory, by name.
            var filtered = await FilteredInventoryAsync(inventoryFilters, offset, limit + 1, cancellationToken);
            response.Inventory = filtered.Take(limit).ToList();
            response.Paging[SearchKinds.Inventory] = new SearchKindPage { Offset = offset, Count = response.Inventory.Count, HasMore = filtered.Count > limit };
            response.TookMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
            return response;
        }
        if (text.Length < MinQueryLength || tokens.Length == 0)
        {
            response.TookMs = stopwatch.Elapsed.TotalMilliseconds;
            return response;
        }

        var run = new SearchRun(tokens, limit, offset) { InventoryFilters = inventoryFilters };

        if (kinds.Contains(SearchKinds.Stations)) response.Stations = await EnrichStationsAsync(await SearchStationsAsync(run, cancellationToken), cancellationToken);
        if (kinds.Contains(SearchKinds.Controllers)) response.Controllers = await EnrichControllersAsync(await SearchControllersAsync(run, cancellationToken), cancellationToken);
        if (kinds.Contains(SearchKinds.Tickets)) response.Tickets = await SearchTicketsAsync(run, cancellationToken);
        if (kinds.Contains(SearchKinds.Users)) response.Users = await SearchUsersAsync(run, cancellationToken);
        if (kinds.Contains(SearchKinds.Inventory)) response.Inventory = await SearchInventoryAsync(run, cancellationToken);

        foreach (var (kind, page) in run.Paging) response.Paging[kind] = page;
        response.TypoTolerance = run.TypoTolerance;
        response.TookMs = Math.Round(stopwatch.Elapsed.TotalMilliseconds, 2);
        return response;
    }

    // ------------------------------------------------------------------ kinds

    private Task<List<StationSearchHit>> SearchStationsAsync(SearchRun run, CancellationToken ct)
    {
        var spec = new KindSpec<Machine, StationSearchHit>
        {
            Kind = SearchKinds.Stations,
            Source = _db.Machines.AsNoTracking(),
            Columns = Columns<Machine>(m => m.Name, m => m.DisplayName, m => m.CustomIdentifier, m => m.PinnedObjectHandle, m => m.MachineType, m => m.GroupId, m => m.Technology),
            TextColumns = Columns<Machine>(m => m.Name, m => m.DisplayName, m => m.MachineType, m => m.GroupId, m => m.Technology),
            ThenBy = q => q.ThenBy(m => m.Name),
            Projection = m => new StationSearchHit
            {
                Id = m.Id,
                Name = m.Name,
                DisplayName = m.DisplayName,
                CustomIdentifier = m.CustomIdentifier,
                PinnedObjectHandle = m.PinnedObjectHandle,
                MachineType = m.MachineType,
                GroupId = m.GroupId,
                Technology = m.Technology,
                Status = m.Status
            },
            RankFields = h => new[] { h.Name, h.DisplayName, h.CustomIdentifier, h.PinnedObjectHandle, h.MachineType, h.GroupId, h.Technology }
        };
        return SearchKindAsync(spec, run, ct);
    }

    private Task<List<ControllerSearchHit>> SearchControllersAsync(SearchRun run, CancellationToken ct)
    {
        var spec = new KindSpec<ClientPc, ControllerSearchHit>
        {
            Kind = SearchKinds.Controllers,
            Source = _db.ClientPcs.AsNoTracking(),
            Columns = Columns<ClientPc>(c => c.Hostname, c => c.Name, c => c.IpAddress, c => c.MacAddress, c => c.MachineIdentifier),
            TextColumns = Columns<ClientPc>(c => c.Hostname, c => c.Name),
            ThenBy = q => q.ThenBy(c => c.Hostname).ThenBy(c => c.Name),
            Projection = c => new ControllerSearchHit
            {
                Id = c.Id,
                Hostname = c.Hostname,
                Name = c.Name,
                IpAddress = c.IpAddress,
                MacAddress = c.MacAddress,
                MachineIdentifier = c.MachineIdentifier,
                LastOnline = c.LastOnline,
                PinnedObjectHandle = c.PinnedObjectHandle
            },
            RankFields = h => new[] { h.Hostname, h.Name, h.IpAddress, h.MacAddress, h.MachineIdentifier }
        };
        return SearchKindAsync(spec, run, ct);
    }

    private async Task<List<TicketSearchHit>> SearchTicketsAsync(SearchRun run, CancellationToken ct)
    {
        // Stations matching each token are resolved up front (a station name index serves it), so the
        // ticket predicate is an OR over maintenance_tickets columns plus machine_id = ANY(...): every arm
        // has an index (the trigram indexes in Heimdall.Shared.Data.DatabaseObjects.TrigramSearchIndexes, the machine_id foreign-key index).
        var stationIds = new Dictionary<string, List<Guid?>>(StringComparer.Ordinal);
        var joinStationName = false;
        foreach (var token in run.Tokens.Distinct(StringComparer.Ordinal))
        {
            var ids = await _db.Machines.AsNoTracking()
                .Where(ContainsPredicate<Machine>(m => m.Name, token))
                .Select(m => (Guid?)m.Id)
                .Take(_options.TicketStationIdLimit + 1)
                .ToListAsync(ct);
            if (ids.Count > _options.TicketStationIdLimit)
            {
                joinStationName = true;
                break;
            }
            stationIds[token] = ids;
        }

        var spec = new KindSpec<MaintenanceTicket, TicketRow>
        {
            Kind = SearchKinds.Tickets,
            Source = _db.MaintenanceTickets.AsNoTracking(),
            Columns = joinStationName
                ? Columns<MaintenanceTicket>(t => t.TicketNumber, t => t.Title, t => t.Machine!.Name, t => t.AssignedTo, t => t.Tags, t => t.AlarmCode, t => t.Description)
                : Columns<MaintenanceTicket>(t => t.TicketNumber, t => t.Title, t => t.AssignedTo, t => t.Tags, t => t.AlarmCode, t => t.Description),
            ExtraMatch = joinStationName ? null : (token, _) =>
                stationIds.TryGetValue(token, out var ids) && ids.Count > 0 ? t => ids.Contains(t.MachineId) : null,
            TextColumns = Columns<MaintenanceTicket>(t => t.Title, t => t.AssignedTo),
            ThenBy = q => q.ThenByDescending(t => t.CreatedAt),
            Projection = t => new TicketRow
            {
                Id = t.Id,
                TicketNumber = t.TicketNumber,
                Title = t.Title,
                Status = t.Status,
                Priority = t.Priority,
                StationName = t.Machine != null ? t.Machine.Name : null,
                AssignedTo = t.AssignedTo,
                Tags = t.Tags,
                AlarmCode = t.AlarmCode,
                Description = t.Description,
                CreatedAt = t.CreatedAt,
                StationId = t.MachineId,
                StationHandle = t.Machine != null ? t.Machine.PinnedObjectHandle : null,
                ControllerId = t.ClientPcId,
                ControllerHostname = t.ClientPc != null ? t.ClientPc.Hostname : null,
                IsLineStop = t.IsLineStop,
                SlaDueAt = t.SlaDueAt,
                ReservedBy = t.ReservedBy
            },
            // The typo scan reads many rows: leave the (potentially long) description out of it.
            ScanProjection = t => new TicketRow
            {
                Id = t.Id,
                TicketNumber = t.TicketNumber,
                Title = t.Title,
                Status = t.Status,
                Priority = t.Priority,
                StationName = t.Machine != null ? t.Machine.Name : null,
                AssignedTo = t.AssignedTo,
                Tags = t.Tags,
                AlarmCode = t.AlarmCode,
                CreatedAt = t.CreatedAt,
                StationId = t.MachineId,
                StationHandle = t.Machine != null ? t.Machine.PinnedObjectHandle : null,
                ControllerId = t.ClientPcId,
                ControllerHostname = t.ClientPc != null ? t.ClientPc.Hostname : null,
                IsLineStop = t.IsLineStop,
                SlaDueAt = t.SlaDueAt,
                ReservedBy = t.ReservedBy
            },
            RankFields = r => new[] { r.TicketNumber, r.Title, r.StationName, r.AssignedTo, r.Tags, r.AlarmCode, r.Description }
        };

        var rows = await SearchKindAsync(spec, run, ct);
        return rows.Select(r => new TicketSearchHit
        {
            Id = r.Id,
            TicketNumber = r.TicketNumber ?? string.Empty,
            Title = r.Title,
            Status = r.Status,
            Priority = r.Priority,
            StationName = r.StationName,
            AssignedTechnicianName = r.AssignedTo,
            CreatedAt = r.CreatedAt,
            StationId = r.StationId,
            StationHandle = r.StationHandle,
            ControllerId = r.ControllerId,
            ControllerHostname = r.ControllerHostname,
            IsLineStop = r.IsLineStop,
            SlaDueAt = r.SlaDueAt,
            ReservedBy = r.ReservedBy,
            Score = r.Score
        }).ToList();
    }

    private Task<List<UserSearchHit>> SearchUsersAsync(SearchRun run, CancellationToken ct)
    {
        // The user directory is global (owner decision 2026-11-12): every signed-in caller may find
        // every user, across organizations. Callers that may not search users at all are filtered
        // out before this runs (GlobalSearchQuery.CanSearchUsers).
        var users = _db.AuthUsers.AsNoTracking();

        var spec = new KindSpec<AuthUser, UserSearchHit>
        {
            Kind = SearchKinds.Users,
            Source = users,
            Columns = Columns<AuthUser>(u => u.Name, u => u.Email),
            TextColumns = Columns<AuthUser>(u => u.Name, u => u.Email),
            ThenBy = q => q.ThenBy(u => u.Name),
            Projection = u => new UserSearchHit { Id = u.Id, Name = u.Name, Email = u.Email, Role = u.Role },
            RankFields = h => new[] { h.Name, h.Email }
        };
        return SearchKindAsync(spec, run, ct);
    }

    private async Task<List<InventorySearchHit>> SearchInventoryAsync(SearchRun run, CancellationToken ct)
    {
        // Manufacturers are a small reference table: resolve the matching ones up front so the
        // item query stays a single-table OR (which trigram indexes can serve).
        var manufacturers = await _db.Manufacturers.AsNoTracking().Select(m => new { m.Id, m.Name }).ToListAsync(ct);

        var spec = new KindSpec<BaseInventoryItem, InventorySearchHit>
        {
            Kind = SearchKinds.Inventory,
            // Stations share the inventory table (TPT); they are their own search kind.
            Source = await ApplyInventoryFiltersAsync(_db.InventoryItems.AsNoTracking().Where(i => !(i is Machine)), run.InventoryFilters, ct),
            Columns = Columns<BaseInventoryItem>(i => i.Name, i => i.DisplayName, i => i.SerialNumber, i => i.StorageLocation),
            TextColumns = Columns<BaseInventoryItem>(i => i.Name, i => i.DisplayName),
            ExtraMatch = (token, fuzzy) =>
            {
                var ids = manufacturers
                    .Where(m => SearchRanker.ScoreToken(token, m.Name, fuzzy) > 0)
                    .Select(m => (Guid?)m.Id)
                    .ToList();
                return ids.Count == 0 ? null : i => ids.Contains(i.ManufacturerId);
            },
            ThenBy = q => q.ThenBy(i => i.Name),
            Projection = InventoryProjection,
            RankFields = h => new[] { h.Name, h.DisplayName, h.SerialNumber, h.ManufacturerName, h.StorageLocation }
        };
        return await SearchKindAsync(spec, run, ct);
    }

    private static readonly Expression<Func<BaseInventoryItem, InventorySearchHit>> InventoryProjection = i => new InventorySearchHit
    {
        Id = i.Id,
        Name = i.Name,
        DisplayName = i.DisplayName,
        ItemType = i is HardwareComponent ? nameof(HardwareComponent)
                    : i is SoftwareComponent ? nameof(SoftwareComponent)
                    : i is SoftwareAsset ? nameof(SoftwareAsset)
                    : i is PcHardware ? nameof(PcHardware)
                    : "Asset",
        SerialNumber = i.SerialNumber,
        ManufacturerName = i.Manufacturer != null ? i.Manufacturer.Name : null,
        StorageLocation = i.StorageLocation,
        EquipmentStatus = i.EquipmentStatus,
        IsStockItem = i.IsStockItem,
        StockQuantity = i.StockQuantity,
        MinStockThreshold = i.MinStockThreshold,
        Condition = i.Condition,
        MachineId = i.MachineId,
        MachineName = i.Machine != null ? i.Machine.Name : null
    };

    private async Task<List<InventorySearchHit>> FilteredInventoryAsync(InventorySearchFilters filters, int offset, int take, CancellationToken ct)
    {
        var source = await ApplyInventoryFiltersAsync(_db.InventoryItems.AsNoTracking().Where(i => !(i is Machine)), filters, ct);
        return await source.OrderBy(i => i.Name).ThenBy(i => i.Id).Skip(offset).Take(take).Select(InventoryProjection).ToListAsync(ct);
    }

    // ------------------------------------------------------------------ enrichment (final page only)

    /// <summary>
    /// Controller, open-ticket count and line name of each station of the page (three queries; controllers and tickets
    /// tenant-scoped, machine groups readable by every signed-in user).
    /// </summary>
    private async Task<List<StationSearchHit>> EnrichStationsAsync(List<StationSearchHit> hits, CancellationToken ct)
    {
        if (hits.Count == 0) return hits;
        var ids = hits.Select(h => h.Id).ToList();
        var controllers = await _db.StationControllers.AsNoTracking()
            .Where(sc => ids.Contains(sc.MachineId))
            .Join(_db.ClientPcs.AsNoTracking(), sc => sc.ClientPcId, c => c.Id, (sc, c) => new { sc.MachineId, c.Id, c.Hostname, c.Name })
            .ToListAsync(ct);
        var openTickets = await _db.MaintenanceTickets.AsNoTracking()
            .Where(t => t.MachineId != null && ids.Contains(t.MachineId.Value) && t.Status != "Resolved" && t.Status != "Closed")
            .GroupBy(t => t.MachineId!.Value)
            .Select(g => new { MachineId = g.Key, Count = g.Count() })
            .ToListAsync(ct);
        // A station's GroupId is a machine group id, or a legacy free-text line name that names no group.
        var groupIds = hits.Select(h => Guid.TryParse(h.GroupId, out var g) ? g : (Guid?)null).OfType<Guid>().Distinct().ToList();
        var groupNames = groupIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await _db.MachineGroups.AsNoTracking().Where(g => groupIds.Contains(g.Id)).Select(g => new { g.Id, g.Name }).ToDictionaryAsync(g => g.Id, g => g.Name, ct);
        foreach (var hit in hits)
        {
            if (Guid.TryParse(hit.GroupId, out var groupId) && groupNames.TryGetValue(groupId, out var groupName) && !string.IsNullOrWhiteSpace(groupName))
            {
                hit.GroupName = groupName;
            }
            var controller = controllers.Where(c => c.MachineId == hit.Id).OrderBy(c => c.Hostname ?? c.Name).FirstOrDefault();
            if (controller != null)
            {
                hit.ControllerId = controller.Id;
                hit.ControllerHostname = controller.Hostname ?? controller.Name;
            }
            hit.OpenTicketCount = openTickets.FirstOrDefault(t => t.MachineId == hit.Id)?.Count ?? 0;
        }
        return hits;
    }

    /// <summary>First station each controller of the page controls (one query, tenant-scoped).</summary>
    private async Task<List<ControllerSearchHit>> EnrichControllersAsync(List<ControllerSearchHit> hits, CancellationToken ct)
    {
        if (hits.Count == 0) return hits;
        var ids = hits.Select(h => h.Id).ToList();
        var stations = await _db.StationControllers.AsNoTracking()
            .Where(sc => ids.Contains(sc.ClientPcId))
            .Join(_db.Machines.AsNoTracking(), sc => sc.MachineId, m => m.Id, (sc, m) => new { sc.ClientPcId, m.Id, m.Name })
            .ToListAsync(ct);
        foreach (var hit in hits)
        {
            var station = stations.Where(s => s.ClientPcId == hit.Id).OrderBy(s => s.Name).FirstOrDefault();
            if (station != null)
            {
                hit.StationId = station.Id;
                hit.StationName = station.Name;
            }
        }
        return hits;
    }

    /// <summary>Applies the inventory filter tags (manufacturers resolved by name or id up front).</summary>
    private async Task<IQueryable<BaseInventoryItem>> ApplyInventoryFiltersAsync(IQueryable<BaseInventoryItem> source, InventorySearchFilters? filters, CancellationToken ct)
    {
        if (filters == null || filters.IsEmpty) return source;
        if (filters.Manufacturers.Count > 0)
        {
            var names = filters.Manufacturers.Select(m => m.ToLowerInvariant()).ToList();
            var ids = await _db.Manufacturers.AsNoTracking()
                .Where(m => names.Contains(m.Name.ToLower()) || names.Contains(m.Id.ToString()))
                .Select(m => (Guid?)m.Id)
                .ToListAsync(ct);
            source = source.Where(i => ids.Contains(i.ManufacturerId));
        }
        if (filters.Statuses.Count > 0)
        {
            var statuses = filters.Statuses.Select(v => v.ToLowerInvariant()).ToList();
            source = source.Where(i => statuses.Contains(i.EquipmentStatus.ToLower()));
        }
        if (filters.Conditions.Count > 0)
        {
            var conditions = filters.Conditions.Select(v => v.ToLowerInvariant()).ToList();
            source = source.Where(i => conditions.Contains(i.Condition.ToLower()));
        }
        if (filters.ItemTypes.Count > 0)
        {
            var types = filters.ItemTypes.Select(t => t.ToLowerInvariant()).ToHashSet();
            bool hardware = types.Contains("hardwarecomponent"), pc = types.Contains("pchardware"),
                software = types.Contains("softwareasset"), component = types.Contains("softwarecomponent");
            source = source.Where(i => (hardware && i is HardwareComponent) || (pc && i is PcHardware)
                                       || (component && i is SoftwareComponent) || (software && i is SoftwareAsset && !(i is SoftwareComponent)));
        }
        return source;
    }

    // ------------------------------------------------------------------ engine

    private sealed class SearchRun
    {
        /// <summary>Inventory filter tags of the request (inventory kind only).</summary>
        public InventorySearchFilters? InventoryFilters { get; init; }

        public SearchRun(string[] tokens, int limit, int offset)
        {
            Tokens = tokens;
            Limit = limit;
            Offset = offset;
            TypoTokens = tokens.Where(SearchRanker.IsTypoEligible).ToArray();
        }

        public string[] Tokens { get; }
        public string[] TypoTokens { get; }
        public int Limit { get; }
        public int Offset { get; }

        /// <summary>Paging of each searched kind.</summary>
        public Dictionary<string, SearchKindPage> Paging { get; } = new();

        /// <summary>The page of <paramref name="ranked"/> this run asks for; records the kind's paging.</summary>
        public List<TRow> Page<TRow>(string kind, List<TRow> ranked)
        {
            var page = ranked.Skip(Offset).Take(Limit).ToList();
            Paging[kind] = new SearchKindPage { Offset = Offset, Count = page.Count, HasMore = ranked.Count > Offset + Limit };
            return page;
        }

        /// <summary>Weakest typo coverage over the searched kinds: full &gt; trigram &gt; partial.</summary>
        public string TypoTolerance { get; private set; } = "full";

        public void Downgrade(string level)
        {
            if (level == "partial" || TypoTolerance == "full") TypoTolerance = level;
        }
    }

    private sealed class KindSpec<TEntity, TRow> where TEntity : class where TRow : class
    {
        /// <summary>Canonical kind name (<see cref="SearchKinds"/>), the key of the kind's paging.</summary>
        public required string Kind { get; init; }

        /// <summary>Tenant-scoped rows of the kind.</summary>
        public required IQueryable<TEntity> Source { get; init; }

        /// <summary>Columns a token may match, most important first; the first one drives the coarse SQL order.</summary>
        public required IReadOnlyList<Expression<Func<TEntity, string?>>> Columns { get; init; }

        /// <summary>Free-text columns pg_trgm compares typo-eligible tokens with.</summary>
        public required IReadOnlyList<Expression<Func<TEntity, string?>>> TextColumns { get; init; }

        /// <summary>Additional way a token can match a row (e.g. through a pre-resolved reference).</summary>
        public Func<string, bool, Expression<Func<TEntity, bool>>?>? ExtraMatch { get; init; }

        /// <summary>Order among rows of the same coarse relevance.</summary>
        public required Func<IOrderedQueryable<TEntity>, IOrderedQueryable<TEntity>> ThenBy { get; init; }

        public required Expression<Func<TEntity, TRow>> Projection { get; init; }

        /// <summary>Lighter projection for the typo scan; defaults to <see cref="Projection"/>.</summary>
        public Expression<Func<TEntity, TRow>>? ScanProjection { get; init; }

        /// <summary>Values the ranker scores, in the same order of importance as <see cref="Columns"/>.</summary>
        public required Func<TRow, IReadOnlyList<string?>> RankFields { get; init; }
    }

    private async Task<List<TRow>> SearchKindAsync<TEntity, TRow>(KindSpec<TEntity, TRow> spec, SearchRun run, CancellationToken ct)
        where TEntity : class
        where TRow : SearchHit
    {
        // 1. Literal pass: every token is a substring of some column.
        var literal = spec.Source;
        foreach (var token in run.Tokens)
        {
            literal = literal.Where(TokenPredicate(spec, token, fuzzy: false));
        }

        // Enough candidates for the requested page plus one row that tells whether another page follows.
        var candidates = await spec.ThenBy(literal.OrderBy(CoarseRank(spec.Columns[0], run.Tokens[0])))
            .Take(Math.Max(_options.CandidateLimit, run.Offset + run.Limit + 1))
            .Select(spec.Projection)
            .ToListAsync(ct);

        var ranked = Rank(spec, candidates, run.Tokens);
        if (ranked.Count > 0 || run.TypoTokens.Length == 0)
        {
            return run.Page(spec.Kind, ranked);
        }

        // 2. Typo pass, only for a kind without any literal match (it reads many more rows):
        //    tokens with digits still have to match literally; the others may match with a typo.
        var loose = spec.Source;
        foreach (var token in run.Tokens.Except(run.TypoTokens))
        {
            loose = loose.Where(TokenPredicate(spec, token, fuzzy: false));
        }

        var scanProjection = spec.ScanProjection ?? spec.Projection;
        var scan = await spec.ThenBy(loose.OrderBy(CoarseRank(spec.Columns[0], run.Tokens[0])))
            .Take(_options.TypoScanLimit + 1)
            .Select(scanProjection)
            .ToListAsync(ct);

        if (scan.Count > _options.TypoScanLimit)
        {
            // Too many rows to check one by one.
            List<TRow>? narrowed = null;
            if (await TrigramsAvailableAsync(ct))
            {
                try
                {
                    narrowed = await TrigramCandidatesAsync(spec, loose, run, scanProjection, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // Typo matching is best effort: never fail a search because the trigram query could not run.
                    narrowed = null;
                }
            }

            if (narrowed != null)
            {
                scan = narrowed;
                run.Downgrade("trigram");
            }
            else
            {
                scan.RemoveAt(scan.Count - 1);
                run.Downgrade("partial");
            }
        }

        return run.Page(spec.Kind, Rank(spec, scan, run.Tokens));
    }

    /// <summary>Rows that match every typo-eligible token literally or by pg_trgm word similarity.</summary>
    private async Task<List<TRow>> TrigramCandidatesAsync<TEntity, TRow>(
        KindSpec<TEntity, TRow> spec,
        IQueryable<TEntity> loose,
        SearchRun run,
        Expression<Func<TEntity, TRow>> projection,
        CancellationToken ct)
        where TEntity : class
        where TRow : SearchHit
    {
        var narrowed = loose;
        foreach (var token in run.TypoTokens)
        {
            narrowed = narrowed.Where(TokenPredicate(spec, token, fuzzy: true));
        }
        var query = spec.ThenBy(narrowed.OrderBy(CoarseRank(spec.Columns[0], run.Tokens[0])))
            .Take(_options.TypoScanLimit)
            .Select(projection);

        // The `<%` operator reads its threshold from a setting; scope the change to one transaction.
        var ownsTransaction = _db.Database.CurrentTransaction == null;
        var transaction = ownsTransaction ? await _db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            var threshold = _options.TrigramThreshold.ToString(CultureInfo.InvariantCulture);
            await _db.Database.ExecuteSqlRawAsync(
                "SELECT set_config('pg_trgm.word_similarity_threshold', {0}, true)", new object[] { threshold }, ct);
            var rows = await query.ToListAsync(ct);
            if (transaction != null) await transaction.CommitAsync(ct);
            return rows;
        }
        finally
        {
            if (transaction != null) await transaction.DisposeAsync();
        }
    }

    private static List<TRow> Rank<TEntity, TRow>(KindSpec<TEntity, TRow> spec, List<TRow> rows, string[] tokens)
        where TEntity : class
        where TRow : SearchHit
    {
        var ranked = new List<TRow>(rows.Count);
        foreach (var row in rows)
        {
            row.Score = Math.Round(SearchRanker.ScoreRecord(tokens, spec.RankFields(row)), 4);
            if (row.Score > 0) ranked.Add(row);
        }
        // Stable: equally relevant rows keep the SQL order.
        return ranked.OrderByDescending(row => row.Score).ToList();
    }

    private async Task<bool> TrigramsAvailableAsync(CancellationToken ct)
    {
        if (_options.TrigramsAvailable is bool forced) return forced;
        if (!_isNpgsql) return false;

        var connection = _db.Database.GetDbConnection();
        var key = $"{connection.DataSource}/{connection.Database}";
        if (TrigramProbes.TryGetValue(key, out var probe) && DateTime.UtcNow - probe.CheckedUtc < TrigramProbeLifetime)
        {
            return probe.Available;
        }

        bool available;
        try
        {
            available = await _db.Database
                .SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') AS \"Value\"")
                .SingleAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            available = false;
        }
        TrigramProbes[key] = (available, DateTime.UtcNow);
        return available;
    }

    // ------------------------------------------------------------------ expressions

    private static IReadOnlyList<Expression<Func<T, string?>>> Columns<T>(params Expression<Func<T, string?>>[] columns) => columns;

    /// <summary>LIKE pattern matching <paramref name="token"/> anywhere (or at the start) of a column.</summary>
    private static string LikePattern(string token, bool prefixOnly = false)
    {
        var escaped = token.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        return prefixOnly ? escaped + "%" : "%" + escaped + "%";
    }

    /// <summary>
    /// Wraps a value so EF sends it as a SQL parameter. A constant in the expression tree would be
    /// inlined into the SQL text and give every search term its own compiled query.
    /// </summary>
    private static Expression AsParameter<TValue>(TValue value)
    {
        Expression<Func<TValue>> captured = () => value;
        return captured.Body;
    }

    private static readonly Expression EfFunctions = Expression.Property(null, typeof(EF).GetProperty(nameof(EF.Functions))!);

    private static readonly MethodInfo WordSimilarMethod = typeof(NpgsqlTrigramsDbFunctionsExtensions).GetMethod(
        nameof(NpgsqlTrigramsDbFunctionsExtensions.TrigramsAreWordSimilar),
        new[] { typeof(DbFunctions), typeof(string), typeof(string) })!;

    /// <summary>A token matches a row when any column contains it (or, with <paramref name="fuzzy"/>, is word-similar to it).</summary>
    private Expression<Func<TEntity, bool>> TokenPredicate<TEntity, TRow>(KindSpec<TEntity, TRow> spec, string token, bool fuzzy)
        where TEntity : class
        where TRow : class
    {
        var row = Expression.Parameter(typeof(TEntity), "row");
        var pattern = AsParameter(LikePattern(token));
        var escape = Expression.Constant("\\");

        Expression? body = null;
        foreach (var column in spec.Columns)
        {
            var like = Expression.Call(_likeMethod, EfFunctions, Rebind(column, row), pattern, escape);
            body = body == null ? like : Expression.OrElse(body, like);
        }

        if (fuzzy)
        {
            var tokenParameter = AsParameter(token);
            foreach (var column in spec.TextColumns)
            {
                body = Expression.OrElse(body!, Expression.Call(WordSimilarMethod, EfFunctions, tokenParameter, Rebind(column, row)));
            }
        }

        var extra = spec.ExtraMatch?.Invoke(token, fuzzy);
        if (extra != null) body = Expression.OrElse(body!, Rebind(extra, row));

        return Expression.Lambda<Func<TEntity, bool>>(body!, row);
    }

    /// <summary>Case-insensitive "column contains <paramref name="token"/>" (ILIKE on PostgreSQL), as a query predicate.</summary>
    private Expression<Func<T, bool>> ContainsPredicate<T>(Expression<Func<T, string?>> column, string token)
    {
        var row = Expression.Parameter(typeof(T), "row");
        var like = Expression.Call(_likeMethod, EfFunctions, Rebind(column, row), AsParameter(LikePattern(token)), Expression.Constant("\\"));
        return Expression.Lambda<Func<T, bool>>(like, row);
    }

    /// <summary>0 when the main column starts with the first token, 1 when it contains it, 2 otherwise.</summary>
    private Expression<Func<TEntity, int>> CoarseRank<TEntity>(Expression<Func<TEntity, string?>> column, string token)
    {
        var row = Expression.Parameter(typeof(TEntity), "row");
        var value = Rebind(column, row);
        var escape = Expression.Constant("\\");
        var startsWith = Expression.Call(_likeMethod, EfFunctions, value, AsParameter(LikePattern(token, prefixOnly: true)), escape);
        var contains = Expression.Call(_likeMethod, EfFunctions, value, AsParameter(LikePattern(token)), escape);
        var body = Expression.Condition(startsWith, Expression.Constant(0),
            Expression.Condition(contains, Expression.Constant(1), Expression.Constant(2)));
        return Expression.Lambda<Func<TEntity, int>>(body, row);
    }

    /// <summary>Body of <paramref name="lambda"/> with its parameter replaced by <paramref name="parameter"/>.</summary>
    private static Expression Rebind(LambdaExpression lambda, ParameterExpression parameter) =>
        new ParameterReplacer(lambda.Parameters[0], parameter).Visit(lambda.Body);

    private sealed class ParameterReplacer : ExpressionVisitor
    {
        private readonly ParameterExpression _from;
        private readonly ParameterExpression _to;

        public ParameterReplacer(ParameterExpression from, ParameterExpression to)
        {
            _from = from;
            _to = to;
        }

        protected override Expression VisitParameter(ParameterExpression node) => node == _from ? _to : base.VisitParameter(node);
    }

    private sealed class TicketRow : SearchHit
    {
        public Guid Id { get; set; }
        public string? TicketNumber { get; set; }
        public string Title { get; set; } = string.Empty;
        public string? Status { get; set; }
        public string? Priority { get; set; }
        public string? StationName { get; set; }
        public string? AssignedTo { get; set; }
        public string? Tags { get; set; }
        public string? AlarmCode { get; set; }
        public string? Description { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public Guid? StationId { get; set; }
        public string? StationHandle { get; set; }
        public Guid? ControllerId { get; set; }
        public string? ControllerHostname { get; set; }
        public bool IsLineStop { get; set; }
        public DateTimeOffset? SlaDueAt { get; set; }
        public string? ReservedBy { get; set; }
    }
}
