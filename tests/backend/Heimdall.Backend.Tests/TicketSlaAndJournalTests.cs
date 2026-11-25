using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Ticket SLA due dates (set by the backend from the priority policy), server-side SLA compliance
/// and warnings, and the ticket comment / service log read endpoints.
/// </summary>
public class TicketSlaAndJournalTests
{
    private static AppDbContext NewDb(string? organizationScope = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"sla-{Guid.NewGuid():N}").Options);
        db.CurrentOrganizationId = organizationScope;
        return db;
    }

    [Theory]
    [InlineData("Critical", 12)]
    [InlineData("High", 24)]
    [InlineData("Medium", 72)]
    [InlineData("Low", 168)]
    [InlineData("unknown", 72)]
    public async Task Create_SetsTheDueDateFromThePriority_IgnoringAClientValue(string priority, double hours)
    {
        await using var db = NewDb();
        var created = DateTimeOffset.Parse("2026-11-13T08:00:00Z");
        var ticket = await new MaintenanceTicketRepository(db).CreateAsync(new MaintenanceTicket
        {
            Title = "Jam",
            Priority = priority,
            CreatedAt = created,
            SlaDueAt = created.AddYears(1)
        });
        Assert.Equal(created.AddHours(hours), ticket.SlaDueAt);
    }

    [Fact]
    public async Task StoredPolicy_AndPriorityChanges_MoveTheDueDate()
    {
        await using var db = NewDb();
        db.SystemSettings.Add(new SystemSetting { Key = TicketSlaPolicy.SettingKey, Category = TicketSlaPolicy.SettingKey, ValueJson = "{\"criticalHours\":4,\"highHours\":-1}" });
        await db.SaveChangesAsync();
        var repository = new MaintenanceTicketRepository(db);
        var created = DateTimeOffset.Parse("2026-11-13T08:00:00Z");

        var ticket = await repository.CreateAsync(new MaintenanceTicket { Title = "Jam", Priority = "High", CreatedAt = created });
        Assert.Equal(created.AddHours(24), ticket.SlaDueAt); // invalid stored value keeps the default

        var escalated = await repository.UpdateAsync(new MaintenanceTicket { Id = ticket.Id, Title = "Jam", Priority = "Critical", Status = "Open" });
        Assert.Equal(created.AddHours(4), escalated!.SlaDueAt);
    }

    [Fact]
    public void Policy_Parse_FallsBackPerValue()
    {
        var policy = TicketSlaPolicy.Parse("{\"LowHours\":200,\"mediumHours\":\"x\"}");
        Assert.Equal(200, policy.LowHours);
        Assert.Equal(TicketSlaPolicy.Default.MediumHours, policy.MediumHours);
        Assert.Equal(TicketSlaPolicy.Default, TicketSlaPolicy.Parse("not json"));
    }

    [Fact]
    public async Task FleetSummary_ComputesComplianceAndWarnings()
    {
        var now = DateTimeOffset.UtcNow;
        var machine = new Machine { Id = Guid.NewGuid(), Name = "Press 1" };
        var tickets = new FakeMaintenanceTicketRepository
        {
            Tickets =
            {
                // Met: resolved before the due date.
                new MaintenanceTicket { Id = Guid.NewGuid(), Title = "met", Priority = "High", Status = "Resolved", CreatedAt = now.AddHours(-30), ResolvedAt = now.AddHours(-20), SlaDueAt = now.AddHours(-6) },
                // Missed: resolved after the due date.
                new MaintenanceTicket { Id = Guid.NewGuid(), Title = "late", Priority = "Critical", Status = "Closed", CreatedAt = now.AddHours(-30), ResolvedAt = now.AddHours(-1), SlaDueAt = now.AddHours(-18) },
                // Missed and warned: open past the due date.
                new MaintenanceTicket { Id = Guid.NewGuid(), Title = "overdue", Priority = "Medium", Status = "Open", MachineId = machine.Id, CreatedAt = now.AddHours(-80), SlaDueAt = now.AddHours(-8) },
                // At risk: open, 2 of 24 hours left.
                new MaintenanceTicket { Id = Guid.NewGuid(), Title = "close call", Priority = "High", Status = "InProgress", CreatedAt = now.AddHours(-22), SlaDueAt = now.AddHours(2) },
                // Fine: open with most of its window left.
                new MaintenanceTicket { Id = Guid.NewGuid(), Title = "fresh", Priority = "Low", Status = "Open", CreatedAt = now.AddHours(-1), SlaDueAt = now.AddHours(167) },
                // Legacy ticket without a due date: not part of the compliance sample.
                new MaintenanceTicket { Id = Guid.NewGuid(), Title = "legacy", Priority = "Low", Status = "Open", CreatedAt = now.AddHours(-2) }
            }
        };
        var service = new PredictiveMaintenanceService(new FakeAssetRepository { Machines = { machine } }, new FakeControllerRepository(),
            tickets, new FakeMemoryCacheService(), NullLogger<PredictiveMaintenanceService>.Instance);

        var summary = await service.GetFleetSummaryAsync(TimeSpan.FromDays(7));

        Assert.Equal(5, summary.SlaTicketCount);
        Assert.Equal(2, summary.SlaBreachedCount);
        Assert.Equal(60.0, summary.SlaCompliancePercentage);
        Assert.Equal(1, summary.MaintenanceBacklog.CriticalBreached);
        Assert.Equal(2, summary.SlaWarningTotal);
        Assert.Equal(new[] { "overdue", "close call" }, summary.SlaWarnings.Select(w => w.Title));
        Assert.Equal("Breached", summary.SlaWarnings[0].State);
        Assert.Equal("Press 1", summary.SlaWarnings[0].MachineName);
        Assert.Equal("AtRisk", summary.SlaWarnings[1].State);
        Assert.InRange(summary.SlaWarnings[1].MinutesRemaining, 110, 121);
    }

    [Fact]
    public async Task Comments_AndServiceLogs_AreReadableForVisibleTicketsOnly()
    {
        var databaseName = $"journal-{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName).Options;
        var ticket = new MaintenanceTicket { Id = Guid.NewGuid(), Title = "Jam", OrganizationId = "org-a" };
        var machine = new Machine { Id = Guid.NewGuid(), Name = "Press 1", OrganizationId = "org-a" };
        await using (var seed = new AppDbContext(options))
        {
            seed.MaintenanceTickets.Add(ticket);
            seed.Machines.Add(machine);
            seed.TicketComments.AddRange(
                new TicketComment { MaintenanceTicketId = ticket.Id, Author = "a", Content = "second", CreatedAt = DateTimeOffset.UtcNow },
                new TicketComment { MaintenanceTicketId = ticket.Id, Author = "a", Content = "first", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) });
            seed.MachineServiceLogs.AddRange(
                new MachineServiceLog { MachineId = machine.Id, Author = "t", Summary = "linked", LinkedTicketId = ticket.Id, Timestamp = DateTimeOffset.UtcNow.AddMinutes(-1) },
                new MachineServiceLog { MachineId = machine.Id, Author = "t", Summary = "other", Timestamp = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
        }

        var orgA = new AppDbContext(options) { CurrentOrganizationId = "org-a" };
        var repositoryA = new MaintenanceTicketRepository(orgA);
        Assert.Equal(new[] { "first", "second" }, (await repositoryA.GetCommentsAsync(ticket.Id))!.Select(c => c.Content));
        Assert.Equal("linked", Assert.Single((await repositoryA.GetServiceLogsAsync(ticket.Id))!).Summary);
        var added = await repositoryA.AddCommentAsync(ticket.Id, "Engineer A", "third");
        Assert.NotNull(added);

        var orgB = new AppDbContext(options) { CurrentOrganizationId = "org-b" };
        var repositoryB = new MaintenanceTicketRepository(orgB);
        Assert.Null(await repositoryB.GetCommentsAsync(ticket.Id));
        Assert.Null(await repositoryB.AddCommentAsync(ticket.Id, "Engineer B", "intrusion"));
        Assert.Null(await repositoryB.GetServiceLogsAsync(ticket.Id));

        var machinesA = new MachineController(new StationRepository(orgA), orgA);
        var journal = Assert.IsAssignableFrom<IReadOnlyList<MachineServiceLogDto>>(
            Assert.IsType<OkObjectResult>((await machinesA.GetServiceLogs(machine.Id.ToString(), limit: 1)).Result).Value);
        Assert.Equal("other", Assert.Single(journal).Summary);
        var machinesB = new MachineController(new StationRepository(orgB), orgB);
        Assert.IsType<NotFoundResult>((await machinesB.GetServiceLogs(machine.Id.ToString())).Result);
    }
}
