using System.Net;
using System.Net.Http.Json;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// <c>POST api/v1/tickets/machine-raised</c> has no user session but needs the agent key or the BFF service key
/// (<see cref="MachineCallerKeys"/>); Development / Test without configured keys stays open.
/// </summary>
public class MachineRaisedTicketAuthTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AgentKey = "agent-key-0123456789abcdef";
    private const string ServiceKey = "bff-service-key-0123456789abcdef0123456789";
    private readonly CustomWebApplicationFactory _factory;

    public MachineRaisedTicketAuthTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Theory]
    // Production: the presented header decides, a wrong key never falls through to the other secret.
    [InlineData(AgentKey, AgentKey, null, null, false, MachineCallerDecision.Agent)]
    [InlineData(AgentKey, "wrong", ServiceKey, ServiceKey, false, MachineCallerDecision.Unauthorized)]
    [InlineData(AgentKey, null, ServiceKey, ServiceKey, false, MachineCallerDecision.BffService)]
    [InlineData(AgentKey, null, ServiceKey, "wrong", false, MachineCallerDecision.Unauthorized)]
    [InlineData(AgentKey, null, null, null, false, MachineCallerDecision.Unauthorized)]
    [InlineData(null, AgentCredentials.DevelopmentKey, null, null, false, MachineCallerDecision.NotConfigured)]
    [InlineData(null, null, null, null, false, MachineCallerDecision.NotConfigured)]
    [InlineData(null, null, "short", "short", false, MachineCallerDecision.NotConfigured)]
    // Development / Test: unset keys and the well-known dev agent key are accepted, a wrong configured key is not.
    [InlineData(null, null, null, null, true, MachineCallerDecision.DevelopmentBypass)]
    [InlineData(AgentKey, null, null, null, true, MachineCallerDecision.DevelopmentBypass)]
    [InlineData(AgentKey, AgentCredentials.DevelopmentKey, null, null, true, MachineCallerDecision.Agent)]
    [InlineData(AgentKey, "wrong", null, null, true, MachineCallerDecision.Unauthorized)]
    [InlineData(null, null, ServiceKey, "wrong", true, MachineCallerDecision.Unauthorized)]
    public void Decide(string? agentConfigured, string? agentPresented, string? serviceConfigured, string? servicePresented,
        bool development, MachineCallerDecision expected) =>
        Assert.Equal(expected, MachineCallerKeys.Decide(agentConfigured, agentPresented, serviceConfigured, servicePresented, development));

    /// <summary>A station of org-m bound to the controller HW-BOUND, and another organisation's station.</summary>
    private static async Task<(Guid Station, Guid Foreign)> SeedStationAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var station = new Machine { Id = Guid.NewGuid(), Name = "Press", CustomIdentifier = "OP-" + suffix, OrganizationId = "org-m" };
        var foreign = new Machine { Id = Guid.NewGuid(), Name = "Other press", CustomIdentifier = "OX-" + suffix, OrganizationId = "org-x" };
        var controller = new ClientPc { Id = Guid.NewGuid(), Name = "IPC", Hostname = "ipc-" + suffix, MacAddress = "02:00:00:" + suffix[..2] + ":" + suffix[2..4] + ":" + suffix[4..6], MachineIdentifier = "HW-BOUND-" + suffix, OrganizationId = "org-m" };
        db.Machines.AddRange(station, foreign);
        db.ClientPcs.Add(controller);
        db.StationControllers.Add(new StationController { MachineId = station.Id, ClientPcId = controller.Id });
        await db.SaveChangesAsync();
        return (station.Id, foreign.Id);
    }

    private static string BoundController(IServiceProvider services, Guid station)
    {
        using var db = services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContext();
        return db.StationControllers.Where(sc => sc.MachineId == station).Select(sc => sc.ClientPc!.MachineIdentifier!).Single();
    }

    private static HttpRequestMessage Raise(Guid stationId, string? header = null, string? value = null, string? machineIdentifier = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tickets/machine-raised")
        {
            Content = JsonContent.Create(new { machineId = stationId, alarmCode = "ALM-1", title = "Fault", description = "x", priority = "High" })
        };
        if (header != null) request.Headers.Add(header, value);
        if (machineIdentifier != null) request.Headers.Add(AgentCredentials.MachineIdentifierHeaderName, machineIdentifier);
        return request;
    }

    [Fact]
    public async Task WithoutConfiguredKeys_TheTestHostStaysOpen()
    {
        var (station, _) = await SeedStationAsync(_factory.Services);
        var response = await _factory.CreateClient().SendAsync(Raise(station));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task WithConfiguredKeys_OnlyTheAgentOrServiceKeyRaisesATicket()
    {
        await using var keyed = _factory.WithWebHostBuilder(b => b
            .UseSetting(AgentCredentials.KeyEnvironmentVariable, AgentKey)
            .UseSetting(BffServiceKey.EnvironmentVariable, ServiceKey));
        var (station, _) = await SeedStationAsync(keyed.Services);
        var controller = BoundController(keyed.Services, station);
        var client = keyed.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, "wrong", controller))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Raise(station, BffServiceKey.HeaderName, "wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, AgentKey, controller))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Raise(station, BffServiceKey.HeaderName, ServiceKey))).StatusCode);
    }

    [Fact]
    public async Task AgentKey_RaisesOnlyForAStationBoundToTheCallingDevice()
    {
        await using var keyed = _factory.WithWebHostBuilder(b => b.UseSetting(AgentCredentials.KeyEnvironmentVariable, AgentKey));
        var (station, foreign) = await SeedStationAsync(keyed.Services);
        var controller = BoundController(keyed.Services, station);
        var client = keyed.CreateClient();

        // No device named, another device, or another organisation's station: refused, nothing created.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, AgentKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, AgentKey, "HW-SOMEONE-ELSE"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Raise(foreign, AgentCredentials.HttpHeaderName, AgentKey, controller))).StatusCode);
        await using (var db = await keyed.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            Assert.False(await db.MaintenanceTickets.AnyAsync(t => t.MachineId == station || t.MachineId == foreign));
        }

        var created = await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, AgentKey, controller));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        // The ticket id and number plus how the error code resolved (catalog data the PLC reports against):
        // no assignee, group or delegation recipe names.
        var body = await created.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.Equal(new[] { "errorCatalogRevision", "errorDefinitionId", "errorDefinitionVersion", "errorResolution", "ticketId", "ticketNumber" },
            body.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
    }
}
