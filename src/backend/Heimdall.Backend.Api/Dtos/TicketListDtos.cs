namespace Heimdall.Backend.Api.Dtos;

using System.Collections.Generic;
using Heimdall.Shared.Entities;

/// <summary>
/// Paging part of <c>GET /api/v1/tickets</c>. With <c>limit</c> or <c>cursor</c> the endpoint answers one
/// <see cref="TicketPageDto"/>; without them the whole (status-filtered) list as before.
/// </summary>
public sealed class TicketListQuery
{
    /// <summary>Rows per page, 1-200 (default 50).</summary>
    public int? Limit { get; set; }

    /// <summary>Opaque keyset cursor of the previous page (valid only with the same sort and direction).</summary>
    public string? Cursor { get; set; }

    /// <summary><c>Critical</c>, <c>High</c>, <c>Medium</c> or <c>Low</c>.</summary>
    public string? Priority { get; set; }

    /// <summary>Machine group of the ticket's station (<c>Machine.GroupId</c>, line or sub-line group id).</summary>
    public string? Group { get; set; }

    /// <summary>The ticket's station (machine id): only its tickets. Also applies to the whole list (without paging).</summary>
    public Guid? StationId { get; set; }

    /// <summary>Case-insensitive substring of ticket number, title, description, assignee or department.</summary>
    public string? Q { get; set; }

    /// <summary><c>lifecycle</c> (default: Open, InProgress, Pending, Resolved, Closed), <c>created</c>, <c>priority</c>, <c>sla</c> or <c>title</c>.</summary>
    public string? Sort { get; set; }

    /// <summary><c>asc</c> (default) or <c>desc</c>; ties are newest first.</summary>
    public string? Dir { get; set; }
}

/// <summary>One page of tickets.</summary>
public sealed class TicketPageDto
{
    public IReadOnlyList<MaintenanceTicket> Items { get; set; } = new List<MaintenanceTicket>();
    /// <summary>Cursor of the next page; null on the last page.</summary>
    public string? NextCursor { get; set; }
    /// <summary>Tickets matching the whole filter, status included.</summary>
    public int Total { get; set; }
    /// <summary>Tickets per status over the filter without the status (the kanban column headers).</summary>
    public IReadOnlyDictionary<string, int> CountsByStatus { get; set; } = new Dictionary<string, int>();
}
