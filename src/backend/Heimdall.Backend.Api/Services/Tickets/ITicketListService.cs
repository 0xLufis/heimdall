namespace Heimdall.Backend.Api.Services.Tickets;

using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Dtos;

/// <summary>
/// Tickets a page at a time, filtered, sorted and counted in the database (keyset cursor), on the
/// request's tenant-filtered context: the ticket list and the kanban columns no longer need every ticket.
/// </summary>
public interface ITicketListService
{
    /// <summary>
    /// One page of the caller's tickets with <paramref name="status"/> and <paramref name="query"/>. Throws
    /// <see cref="TicketListQueryException"/> for an unknown sort, direction or a foreign / damaged cursor.
    /// </summary>
    Task<TicketPageDto> GetPageAsync(string? status, TicketListQuery query, CancellationToken cancellationToken = default);
}
