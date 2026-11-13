using System.Net;
using System.Net.Http.Json;
using App.Backend.Api.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Kiosk terminals raise tickets through the BFF (service key), only for stations bound to the
/// workstation; the workstation-identity lookup is restricted to the BFF as well.
/// </summary>
public class TerminalTicketTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string ServiceKey = "bff-service-key-0123456789abcdef0123456789";
    private readonly CustomWebApplicationFactory _factory;

    public TerminalTicketTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Theory]
    [InlineData(null, null, true, 200)]
    [InlineData(null, null, false, 503)]
    [InlineData("short", "short", false, 503)]
    [InlineData(ServiceKey, ServiceKey, false, 200)]
    [InlineData(ServiceKey, "wrong", true, 401)]
    [InlineData(ServiceKey, null, false, 401)]
    public void Decide_FailsClosedOutsideDevelopment(string? configured, string? presented, bool development, int expected) =>
        Assert.Equal(expected, BffServiceKey.Decide(configured, presented, development));

    private async Task<(Guid PcId, Guid Bound, Guid Foreign)> SeedAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "KIOSK-" + Guid.NewGuid().ToString("N")[..6], MacAddress = "02:00:00:00:00:" + Random.Shared.Next(10, 99), MachineIdentifier = Guid.NewGuid().ToString() };
        var bound = new Machine { Id = Guid.NewGuid(), Name = "Press", CustomIdentifier = "OP-" + Guid.NewGuid().ToString("N")[..4], OrganizationId = "org-k" };
        var foreign = new Machine { Id = Guid.NewGuid(), Name = "Other", OrganizationId = "org-k" };
        db.ClientPcs.Add(pc);
        db.Machines.AddRange(bound, foreign);
        db.StationControllers.Add(new StationController { MachineId = bound.Id, ClientPcId = pc.Id, Role = "Primary" });
        await db.SaveChangesAsync();
        return (pc.Id, bound.Id, foreign.Id);
    }

    [Fact]
    public async Task Terminal_RaisesATicket_ForItsBoundStationOnly()
    {
        var (pcId, bound, foreign) = await SeedAsync(_factory.Services);
        var client = _factory.CreateClient();

        var created = await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = bound.ToString(), errorCode = "E-42", isLineStop = true, priority = "bogus" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var ticket = await created.Content.ReadFromJsonAsync<MaintenanceTicket>();
        Assert.Equal("Critical", ticket!.Priority);
        Assert.Equal("TerminalKiosk", ticket.OriginatorType);
        Assert.Equal("org-k", ticket.OrganizationId);
        Assert.NotNull(ticket.SlaDueAt);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = foreign.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = Guid.NewGuid(), stationId = bound.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { stationId = bound.ToString() })).StatusCode);
    }

    [Fact]
    public async Task WithAConfiguredKey_TerminalAndWorkstationEndpointsRequireIt()
    {
        await using var keyed = _factory.WithWebHostBuilder(b => b.UseSetting(BffServiceKey.EnvironmentVariable, ServiceKey));
        var (pcId, bound, _) = await SeedAsync(keyed.Services);
        var client = keyed.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/terminal/tickets", new { clientPcId = pcId, stationId = bound.ToString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/pki/workstation-identity", new { certificatePem = "x" })).StatusCode);

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/terminal/tickets") { Content = JsonContent.Create(new { clientPcId = pcId, stationId = bound.ToString() }) };
        request.Headers.Add(BffServiceKey.HeaderName, ServiceKey);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(request)).StatusCode);
    }
}
