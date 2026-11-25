using System.Net.Http.Json;
using System.Text.Json;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Tickets get a stable number per organization when first saved (<see cref="TicketNumbers"/>).</summary>
public class TicketNumberTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public TicketNumberTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void Format_PadsButNeverTruncates()
    {
        Assert.Equal("TKT-000042", TicketNumbers.Format(42));
        Assert.Equal("TKT-1234567", TicketNumbers.Format(1_234_567));
    }

    [Fact]
    public async Task Numbers_AreSequentialPerOrganization_AndStable()
    {
        var factory = TestSupport.NewFactory("ticket-numbers");
        await using (var db = factory.CreateDbContext())
        {
            db.MaintenanceTickets.AddRange(
                new MaintenanceTicket { Title = "a1", OrganizationId = "org-a", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-3) },
                new MaintenanceTicket { Title = "a2", OrganizationId = "org-a", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2) },
                new MaintenanceTicket { Title = "b1", OrganizationId = "org-b" },
                new MaintenanceTicket { Title = "g1" },
                new MaintenanceTicket { Title = "kept", OrganizationId = "org-a", TicketNumber = "TKT-IMPORTED-7" });
            await db.SaveChangesAsync();
        }
        await using (var db = factory.CreateDbContext())
        {
            db.MaintenanceTickets.Add(new MaintenanceTicket { Title = "a3", OrganizationId = "org-a" });
            await db.SaveChangesAsync();

            var numbers = await db.MaintenanceTickets.ToDictionaryAsync(t => t.Title, t => t.TicketNumber);
            Assert.Equal("TKT-000001", numbers["a1"]);
            Assert.Equal("TKT-000002", numbers["a2"]);
            Assert.Equal("TKT-000003", numbers["a3"]);
            Assert.Equal("TKT-000001", numbers["b1"]);
            Assert.Equal("TKT-000001", numbers["g1"]);
            Assert.Equal("TKT-IMPORTED-7", numbers["kept"]);

            // Saving again (an update) keeps the number.
            var a1 = await db.MaintenanceTickets.SingleAsync(t => t.Title == "a1");
            a1.Status = "Closed";
            await db.SaveChangesAsync();
            Assert.Equal("TKT-000001", (await db.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Title == "a1")).TicketNumber);
        }
    }

    [Fact]
    public async Task CreatedTickets_ReturnTheirNumber()
    {
        var response = await _factory.CreateClient().PostAsJsonAsync("/api/v1/tickets", new { title = "Numbered", priority = "Low" });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.StartsWith(TicketNumbers.Prefix, body.GetProperty("ticketNumber").GetString());
    }

    [PostgresFact]
    public async Task ConcurrentWriters_NeverShareANumber_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_ticket_numbers");
        const int writers = 24;
        await Task.WhenAll(Enumerable.Range(0, writers).Select(async i =>
        {
            await using var db = ScratchPostgresDatabase.Context(database.ConnectionString);
            db.MaintenanceTickets.Add(new MaintenanceTicket { Title = $"w{i}", OrganizationId = "org-c" });
            await db.SaveChangesAsync();
        }));

        await using var check = ScratchPostgresDatabase.Context(database.ConnectionString);
        var numbers = await check.MaintenanceTickets.Select(t => t.TicketNumber!).ToListAsync();
        Assert.Equal(Enumerable.Range(1, writers).Select(n => TicketNumbers.Format(n)), numbers.OrderBy(n => n));
        Assert.Equal(writers, (await check.TicketNumberCounters.SingleAsync()).LastNumber);
    }
}
