namespace Heimdall.Infrastructure.Services;

using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Entities;

/// <summary>
/// Announces a saved ticket change to open clients (ticket caches dropped, SignalR events to the ticket's organisation).
/// One implementation serves the REST API and the Lua ticket writes, so both send the same events. Called after the
/// change is saved; a failure to notify never undoes it.
/// </summary>
public interface ITicketChangeNotifier
{
    /// <summary>The ticket's status changed to <paramref name="status"/>: <c>StatusChanged</c>, then <c>TicketUpdated</c>.</summary>
    Task StatusChangedAsync(MaintenanceTicket ticket, string status, CancellationToken cancellationToken = default);

    /// <summary>Another field of the ticket changed (an escalation, an edit): <c>TicketUpdated</c>.</summary>
    Task UpdatedAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default);
}
