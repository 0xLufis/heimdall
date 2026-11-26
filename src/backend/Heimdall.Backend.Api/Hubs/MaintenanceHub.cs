using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Telemetry;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Hubs;

[Authorize(Policy = "MaintenanceOperations")]
[PlatformModule(Heimdall.Contracts.Configuration.PlatformModuleId.Core)]
public class MaintenanceHub : Hub<IMaintenanceClient>
{
    /// <summary>Most stations one connection can subscribe to.</summary>
    public const int MaxStationSubscriptions = 500;

    private const string SubscribedStationsKey = "Heimdall.SubscribedStations";
    private const string StationScopeGroupKey = "Heimdall.StationScopeGroup";

    private readonly IAuthorizationService _authorization;
    private readonly IDbContextFactory<AppDbContext>? _dbContextFactory;
    private readonly HubSessionRegistry? _sessions;

    public MaintenanceHub(IAuthorizationService authorization, IDbContextFactory<AppDbContext>? dbContextFactory = null, HubSessionRegistry? sessions = null)
    {
        _authorization = authorization;
        _dbContextFactory = dbContextFactory;
        _sessions = sessions;
    }

    /// <summary>
    /// Places the connection into the groups its tenant scope allows, using the same rules as
    /// <see cref="TenantScopeMiddleware"/>: platform administrators join the admin groups,
    /// organization members join <c>org:{OrgId}</c> and <c>org-stations:{OrgId}</c>, and callers
    /// without an organization join nothing (they receive no tenant events).
    /// </summary>
    public override async Task OnConnectedAsync()
    {
        // The groups below are fixed for the connection's lifetime: the registry closes it when its session ends or changes
        // (security review r10 C-4), and the client's reconnect joins the groups of the session as it is then.
        if (_sessions != null && _dbContextFactory != null && Context.GetHttpContext() is { } http)
        {
            await _sessions.RegisterAsync(Context, BetterAuthHandler.ResolveSessionToken(http.Request), _dbContextFactory, Context.ConnectionAborted);
        }
        var tenantGroups = await ResolveGroupsAsync(Context.User, _authorization);
        foreach (var group in tenantGroups)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, group);
        }
        var stationScope = StationScopeGroup(tenantGroups);
        if (stationScope != null)
        {
            Context.Items[StationScopeGroupKey] = stationScope;
            await Groups.AddToGroupAsync(Context.ConnectionId, stationScope);
        }
        await base.OnConnectedAsync();
    }

    public static async Task<IReadOnlyList<string>> ResolveGroupsAsync(
        System.Security.Claims.ClaimsPrincipal? user, IAuthorizationService authorization)
    {
        if (user?.Identity?.IsAuthenticated != true) return Array.Empty<string>();

        var scope = await TenantScopeMiddleware.ResolveScopeAsync(user, authorization);
        if (scope == null) return new[] { MaintenanceHubGroups.PlatformAdminGroup };
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel) return Array.Empty<string>();
        // Events whose REST reads need RemoteExecution (Lua run results) go to a narrower group (security review r10 C-3).
        return (await authorization.AuthorizeAsync(user, Heimdall.Contracts.Security.AuthorizationPolicies.RemoteExecution)).Succeeded
            ? new[] { MaintenanceHubGroups.Organization(scope), MaintenanceHubGroups.OrganizationRemoteExecution(scope) }
            : new[] { MaintenanceHubGroups.Organization(scope) };
    }

    /// <summary>The scope-wide station telemetry group matching the connection's tenant group, or null.</summary>
    public static string? StationScopeGroup(IReadOnlyList<string> tenantGroups) => tenantGroups.FirstOrDefault() switch
    {
        null => null,
        MaintenanceHubGroups.PlatformAdminGroup => MaintenanceHubGroups.PlatformAdminStationsGroup,
        var org => MaintenanceHubGroups.OrganizationStations(org["org:".Length..])
    };

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _sessions?.Unregister(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    /// <summary>
    /// Narrows this connection's station telemetry to <paramref name="stationIds"/> (added to earlier
    /// subscriptions): it leaves the scope-wide station group and joins <c>station:{id}</c> per
    /// station. Stations the caller cannot see (another organization's, unknown) are skipped.
    /// Returns the stations now subscribed. Other events (tickets, alerts, inventory) are unaffected.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> SubscribeStations(IReadOnlyList<Guid> stationIds)
    {
        var subscribed = Subscriptions();
        var requested = (stationIds ?? Array.Empty<Guid>()).Where(id => id != Guid.Empty && !subscribed.Contains(id)).Distinct()
            .Take(Math.Max(0, MaxStationSubscriptions - subscribed.Count)).ToList();
        var allowed = await VisibleStationsAsync(requested);
        foreach (var id in allowed)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, MaintenanceHubGroups.Station(id));
            subscribed.Add(id);
        }
        if (subscribed.Count > 0 && Context.Items.TryGetValue(StationScopeGroupKey, out var scopeGroup) && scopeGroup is string group)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, group);
        }
        return subscribed.ToList();
    }

    /// <summary>
    /// Drops station subscriptions (all when <paramref name="stationIds"/> is null or empty). With no
    /// subscription left the connection receives every station of its scope again.
    /// </summary>
    public async Task<IReadOnlyList<Guid>> Unsubscribe(IReadOnlyList<Guid>? stationIds = null)
    {
        var subscribed = Subscriptions();
        var dropped = stationIds is { Count: > 0 } ? subscribed.Intersect(stationIds).ToList() : subscribed.ToList();
        foreach (var id in dropped)
        {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, MaintenanceHubGroups.Station(id));
            subscribed.Remove(id);
        }
        if (subscribed.Count == 0 && Context.Items.TryGetValue(StationScopeGroupKey, out var scopeGroup) && scopeGroup is string group)
        {
            await Groups.AddToGroupAsync(Context.ConnectionId, group);
        }
        return subscribed.ToList();
    }

    private HashSet<Guid> Subscriptions()
    {
        if (Context.Items.TryGetValue(SubscribedStationsKey, out var value) && value is HashSet<Guid> set) return set;
        var created = new HashSet<Guid>();
        Context.Items[SubscribedStationsKey] = created;
        return created;
    }

    /// <summary>The requested stations the caller may see (platform administrators: every existing one).</summary>
    private async Task<List<Guid>> VisibleStationsAsync(List<Guid> requested)
    {
        if (requested.Count == 0 || _dbContextFactory == null) return new List<Guid>();
        var scope = await TenantScopeMiddleware.ResolveScopeAsync(Context.User!, _authorization);
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel) return new List<Guid>();
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var stations = await db.Machines.AsNoTracking().IgnoreQueryFilters()
            .Where(m => requested.Contains(m.Id))
            .Select(m => new { m.Id, m.OrganizationId })
            .ToListAsync();
        return stations.Where(m => scope == null || m.OrganizationId == scope).Select(m => m.Id).ToList();
    }

    // Group membership for tenants is decided by the server from the caller's claims; the only
    // client-invokable methods narrow station telemetry within that scope (SubscribeStations /
    // Unsubscribe). The former JoinTicketGroup/LeaveTicketGroup let any caller join arbitrary groups.
}
