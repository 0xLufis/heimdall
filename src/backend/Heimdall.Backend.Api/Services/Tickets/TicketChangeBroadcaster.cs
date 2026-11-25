namespace Heimdall.Backend.Api.Services.Tickets;

using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Caching;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.SignalR;

/// <summary>
/// The REST API's announcement of a saved ticket change, shared with the Lua ticket writes
/// (<c>DbPlantDataProvider</c>): drops the ticket and dashboard caches, then sends the hub events to the ticket's
/// organisation and platform administrators (<see cref="MaintenanceHubGroups.ForOrganization"/>).
/// </summary>
public sealed class TicketChangeBroadcaster : ITicketChangeNotifier
{
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient> _hub;
    private readonly ICacheService _cache;

    public TicketChangeBroadcaster(IHubContext<MaintenanceHub, IMaintenanceClient> hub, ICacheService cache)
    {
        _hub = hub;
        _cache = cache;
    }

    public async Task StatusChangedAsync(MaintenanceTicket ticket, string status, CancellationToken cancellationToken = default)
    {
        await InvalidateCachesAsync();
        var clients = MaintenanceHubGroups.ForOrganization(_hub.Clients, ticket.OrganizationId);
        await clients.StatusChanged(ticket.Id, status);
        await clients.TicketUpdated(ticket);
    }

    public async Task UpdatedAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        await InvalidateCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hub.Clients, ticket.OrganizationId).TicketUpdated(ticket);
    }

    private async Task InvalidateCachesAsync()
    {
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Tickets.Namespace);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Dashboard.Namespace);
    }
}
