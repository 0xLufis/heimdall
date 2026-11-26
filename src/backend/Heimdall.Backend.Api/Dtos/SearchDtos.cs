namespace Heimdall.Backend.Api.Dtos;

/// <summary>
/// Result of <c>GET /api/v1/search</c>. One list per entity kind, each ordered by relevance.
/// Property names follow the list endpoints of each entity so clients can reuse their mappers.
/// </summary>
public sealed class GlobalSearchResponse
{
    /// <summary>The query as it was searched (trimmed, length-capped).</summary>
    public string Query { get; set; } = string.Empty;

    /// <summary>Kinds that were searched. A requested kind the caller may not search is left out.</summary>
    public List<string> Kinds { get; set; } = new();

    /// <summary>
    /// How typo matching was applied to the kinds that needed it: <c>full</c> (every row was
    /// considered), <c>trigram</c> (pg_trgm narrowed a large table first) or <c>partial</c>
    /// (a large table without pg_trgm: only the first rows were checked for typos).
    /// </summary>
    public string TypoTolerance { get; set; } = "full";

    public double TookMs { get; set; }

    /// <summary>Offset of the first row of every kind (per-kind paging, "show all").</summary>
    public int Offset { get; set; }

    /// <summary>Page size per kind.</summary>
    public int Limit { get; set; }

    /// <summary>
    /// Paging of each searched kind (keyed like <see cref="Kinds"/>): where its page starts, how many
    /// rows it has and whether the next page (<c>offset + limit</c>) has more.
    /// </summary>
    public Dictionary<string, SearchKindPage> Paging { get; set; } = new();

    public List<StationSearchHit> Stations { get; set; } = new();
    public List<ControllerSearchHit> Controllers { get; set; } = new();
    public List<TicketSearchHit> Tickets { get; set; } = new();
    public List<UserSearchHit> Users { get; set; } = new();
    public List<InventorySearchHit> Inventory { get; set; } = new();
}

/// <summary>Paging of one kind of a <see cref="GlobalSearchResponse"/>.</summary>
public sealed class SearchKindPage
{
    public int Offset { get; set; }
    public int Count { get; set; }
    public bool HasMore { get; set; }
}

/// <summary>
/// One search hit. Besides the matched fields every hit carries the ids, handles and status the
/// launcher's preview pane and action panel need (open, show on map, telemetry, create ticket ...),
/// so no further request is required to render or act on it.
/// </summary>
public abstract class SearchHit
{
    /// <summary>Relevance in (0, 1]: exact &gt; prefix &gt; whole word &gt; word prefix &gt; substring &gt; typo.</summary>
    public double Score { get; set; }
}

public sealed class StationSearchHit : SearchHit
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? CustomIdentifier { get; set; }
    public string? PinnedObjectHandle { get; set; }
    public string? MachineType { get; set; }
    public string? GroupId { get; set; }
    /// <summary>
    /// Name of the machine group <see cref="GroupId"/> names, when it is a group id (null for a legacy free-text
    /// line name or an unknown id). Group names are not tenant data: every signed-in user reads every group.
    /// </summary>
    public string? GroupName { get; set; }
    public string? Technology { get; set; }
    public string? Status { get; set; }
    /// <summary>First controller bound to the station (StationController edge), if any.</summary>
    public Guid? ControllerId { get; set; }
    public string? ControllerHostname { get; set; }
    /// <summary>Tickets of the station that are neither resolved nor closed.</summary>
    public int OpenTicketCount { get; set; }
}

public sealed class ControllerSearchHit : SearchHit
{
    public Guid Id { get; set; }
    public string? Hostname { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? IpAddress { get; set; }
    public string? MacAddress { get; set; }
    public string? MachineIdentifier { get; set; }
    public DateTimeOffset? LastOnline { get; set; }
    /// <summary>CAD / floor-plan handle the controller is pinned to.</summary>
    public string? PinnedObjectHandle { get; set; }
    /// <summary>First station the controller controls (StationController edge), if any.</summary>
    public Guid? StationId { get; set; }
    public string? StationName { get; set; }
}

public sealed class TicketSearchHit : SearchHit
{
    public Guid Id { get; set; }
    public string TicketNumber { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string? Status { get; set; }
    public string? Priority { get; set; }
    public string? StationName { get; set; }
    public string? AssignedTechnicianName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Machine id of the ticket's station.</summary>
    public Guid? StationId { get; set; }
    /// <summary>CAD handle of the ticket's station (plant map link).</summary>
    public string? StationHandle { get; set; }
    public Guid? ControllerId { get; set; }
    public string? ControllerHostname { get; set; }
    public bool IsLineStop { get; set; }
    public DateTimeOffset? SlaDueAt { get; set; }
    public string? ReservedBy { get; set; }
}

public sealed class UserSearchHit : SearchHit
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string? Role { get; set; }
}

public sealed class InventorySearchHit : SearchHit
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string ItemType { get; set; } = string.Empty;
    public string? SerialNumber { get; set; }
    public string? ManufacturerName { get; set; }
    public string? StorageLocation { get; set; }
    public string? EquipmentStatus { get; set; }
    public bool IsStockItem { get; set; }
    public int? StockQuantity { get; set; }
    public int? MinStockThreshold { get; set; }
    public string? Condition { get; set; }
    /// <summary>Station the item is installed in, if any.</summary>
    public Guid? MachineId { get; set; }
    public string? MachineName { get; set; }
}
