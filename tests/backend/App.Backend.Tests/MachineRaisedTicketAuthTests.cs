using System.Net;
using System.Net.Http.Json;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace App.Backend.Tests;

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
    [InlineData(null, null, null, null, true, MachineCallerDecision.Agent)]
    [InlineData(AgentKey, null, null, null, true, MachineCallerDecision.Agent)]
    [InlineData(AgentKey, AgentCredentials.DevelopmentKey, null, null, true, MachineCallerDecision.Agent)]
    [InlineData(AgentKey, "wrong", null, null, true, MachineCallerDecision.Unauthorized)]
    [InlineData(null, null, ServiceKey, "wrong", true, MachineCallerDecision.Unauthorized)]
    public void Decide(string? agentConfigured, string? agentPresented, string? serviceConfigured, string? servicePresented,
        bool development, MachineCallerDecision expected) =>
        Assert.Equal(expected, MachineCallerKeys.Decide(agentConfigured, agentPresented, serviceConfigured, servicePresented, development));

    private static async Task<Guid> SeedStationAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var station = new Machine { Id = Guid.NewGuid(), Name = "Press", CustomIdentifier = "OP-" + Guid.NewGuid().ToString("N")[..4], OrganizationId = "org-m" };
        db.Machines.Add(station);
        await db.SaveChangesAsync();
        return station.Id;
    }

    private static HttpRequestMessage Raise(Guid stationId, string? header = null, string? value = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tickets/machine-raised")
        {
            Content = JsonContent.Create(new { machineId = stationId, alarmCode = "ALM-1", title = "Fault", description = "x", priority = "High" })
        };
        if (header != null) request.Headers.Add(header, value);
        return request;
    }

    [Fact]
    public async Task WithoutConfiguredKeys_TheTestHostStaysOpen()
    {
        var station = await SeedStationAsync(_factory.Services);
        var response = await _factory.CreateClient().SendAsync(Raise(station));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task WithConfiguredKeys_OnlyTheAgentOrServiceKeyRaisesATicket()
    {
        await using var keyed = _factory.WithWebHostBuilder(b => b
            .UseSetting(AgentCredentials.KeyEnvironmentVariable, AgentKey)
            .UseSetting(BffServiceKey.EnvironmentVariable, ServiceKey));
        var station = await SeedStationAsync(keyed.Services);
        var client = keyed.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, "wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Raise(station, BffServiceKey.HeaderName, "wrong"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Raise(station, AgentCredentials.HttpHeaderName, AgentKey))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Raise(station, BffServiceKey.HeaderName, ServiceKey))).StatusCode);
    }
}
