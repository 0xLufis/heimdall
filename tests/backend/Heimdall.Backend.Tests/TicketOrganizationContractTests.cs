using System.Net.Http.Json;
using System.Text.Json;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The BFF splits its ticket cache by <c>organizationId</c>: <c>GET /api/v1/tickets</c> and
/// <c>GET /api/v1/tickets/{id}</c> must keep serialising it.
/// </summary>
public class TicketOrganizationContractTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public TicketOrganizationContractTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task TicketReads_SerialiseOrganizationId()
    {
        var ticket = new MaintenanceTicket { Id = Guid.NewGuid(), Title = "Org contract", OrganizationId = "org-contract" };
        var global = new MaintenanceTicket { Id = Guid.NewGuid(), Title = "Global contract" };
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.MaintenanceTickets.AddRange(ticket, global);
            await db.SaveChangesAsync();
        }
        var client = _factory.CreateClient();

        var list = await client.GetFromJsonAsync<JsonElement>("/api/v1/tickets");
        var listed = list.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == ticket.Id);
        Assert.Equal("org-contract", listed.GetProperty("organizationId").GetString());
        var listedGlobal = list.EnumerateArray().Single(t => t.GetProperty("id").GetGuid() == global.Id);
        Assert.Equal(JsonValueKind.Null, listedGlobal.GetProperty("organizationId").ValueKind);

        var single = await client.GetFromJsonAsync<JsonElement>($"/api/v1/tickets/{ticket.Id}");
        Assert.Equal("org-contract", single.GetProperty("organizationId").GetString());
    }
}
