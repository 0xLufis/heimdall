using Microsoft.AspNetCore.SignalR;

namespace Heimdall.Backend.Api.Hubs;

/// <summary>
/// Tenant-aware SignalR addressing for <see cref="MaintenanceHub"/>.
///
/// Every connection joins exactly the groups its tenant scope allows (see
/// <see cref="MaintenanceHub.OnConnectedAsync"/>): a member of organization X joins
/// <c>org:X</c>; platform administrators join <see cref="PlatformAdminGroup"/>. Server-side
/// publishers must address events through <see cref="ForOrganization"/> instead of
/// <c>Clients.All</c>, so one tenant's tickets and telemetry never reach another tenant.
/// <para>
/// Station telemetry (StationTelemetryReceived, StationOscillationReceived) has its own audience
/// (<see cref="ForStation"/>): connections that never subscribed get every station of their scope
/// through <c>org-stations:X</c> / <see cref="PlatformAdminStationsGroup"/>; a connection that called
/// <c>MaintenanceHub.SubscribeStations</c> leaves those and only joins <c>station:{id}</c> for the
/// stations it asked for, so a page showing three stations no longer receives the whole plant.
/// </para>
/// </summary>
public static class MaintenanceHubGroups
{
    /// <summary>Group of platform administrators (unscoped; receive every tenant's events).</summary>
    public const string PlatformAdminGroup = "platform-admins";

    /// <summary>Station telemetry of every organization, for platform administrators that did not subscribe.</summary>
    public const string PlatformAdminStationsGroup = "platform-admins-stations";

    public static string Organization(string organizationId) => $"org:{organizationId}";

    /// <summary>Station telemetry of an organization, for its connections that did not subscribe to stations.</summary>
    public static string OrganizationStations(string organizationId) => $"org-stations:{organizationId}";

    /// <summary>
    /// The organisation's connections whose user holds <c>RemoteExecution</c> (joined at connect time): the audience of
    /// events whose REST reads need that right, such as Lua run results (security review r10 C-3).
    /// </summary>
    public static string OrganizationRemoteExecution(string organizationId) => $"org-remote-execution:{organizationId}";

    /// <summary>One station's telemetry, for connections subscribed to it.</summary>
    public static string Station(Guid stationId) => $"station:{stationId:D}";

    /// <summary>
    /// Clients receiving telemetry of <paramref name="stationId"/>: the unsubscribed connections of its
    /// organization and of platform administrators, plus the connections subscribed to the station.
    /// Stations without an organization: unsubscribed platform administrators and subscribers.
    /// </summary>
    public static IMaintenanceClient ForStation(IHubClients<IMaintenanceClient> clients, string? organizationId, Guid stationId) =>
        string.IsNullOrWhiteSpace(organizationId)
            ? clients.Groups(new[] { PlatformAdminStationsGroup, Station(stationId) })
            : clients.Groups(new[] { OrganizationStations(organizationId), PlatformAdminStationsGroup, Station(stationId) });

    /// <summary>
    /// Clients allowed to read what REST serves only with <c>RemoteExecution</c> for <paramref name="organizationId"/>:
    /// the organisation's <see cref="OrganizationRemoteExecution"/> group plus platform administrators (who all hold the
    /// right); without an organisation, administrators only.
    /// </summary>
    public static IMaintenanceClient ForRemoteExecution(IHubClients<IMaintenanceClient> clients, string? organizationId) =>
        string.IsNullOrWhiteSpace(organizationId)
            ? clients.Group(PlatformAdminGroup)
            : clients.Groups(new[] { OrganizationRemoteExecution(organizationId), PlatformAdminGroup });

    /// <summary>
    /// Clients allowed to see an entity owned by <paramref name="organizationId"/>: that
    /// organization's group plus platform administrators. Entities without an organization are
    /// sent to administrators only (fail closed); tenant users still see such global rows on
    /// their next REST fetch, where the EF tenant filter applies.
    /// </summary>
    public static IMaintenanceClient ForOrganization(IHubClients<IMaintenanceClient> clients, string? organizationId)
    {
        return string.IsNullOrWhiteSpace(organizationId)
            ? clients.Group(PlatformAdminGroup)
            : clients.Groups(new[] { Organization(organizationId), PlatformAdminGroup });
    }
}
