using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Errors;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

public class TicketingComprehensiveTests
{
    private readonly AppDbContext _context;
    private readonly MaintenanceTicketRepository _repository;
    private readonly TestHubContext _hubContext;
    private readonly CacheService _cacheService;
    private readonly MaintenanceTicketController _controller;

    public TicketingComprehensiveTests()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        _context = new AppDbContext(options);
        _repository = new MaintenanceTicketRepository(_context);

        _hubContext = new TestHubContext();

        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var distributedCache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        _cacheService = new CacheService(distributedCache, memoryCache, NullLogger<CacheService>.Instance);

        var factory = new TestDbContextFactory(options);

        _controller = new MaintenanceTicketController(
            _repository,
            _hubContext,
            _cacheService,
            factory
        );
    }

    [Fact]
    public async Task CreateTicket_NamingUnknownUsers_IsRefused_AndCreatesNoAccount()
    {
        _context.AuthUsers.Add(new AuthUser { Id = "usr-known", Name = "Known Tech", Email = "known@heimdall.local", Role = Heimdall.Contracts.Security.HeimdallRoles.Technician });
        await _context.SaveChangesAsync();

        var refused = await _controller.CreateTicket(new CreateTicketRequest { Title = "x", AssignedTo = "usr-mallory" });
        Assert.IsType<BadRequestObjectResult>(refused.Result);
        Assert.Equal(new[] { "usr-known" }, await _context.AuthUsers.AsNoTracking().Select(u => u.Id).ToArrayAsync());
        Assert.Empty(await _context.MaintenanceTickets.AsNoTracking().ToListAsync());

        Assert.IsType<CreatedAtActionResult>((await _controller.CreateTicket(new CreateTicketRequest { Title = "y", AssignedTo = "Known Tech" })).Result);
    }

    [Fact]
    public async Task CreateTicket_WithRobotCollision_TriggersAutomaticEscalationAndHandOff()
    {
        // The ticket's machine must exist (and be visible to the caller).
        var robot = new Machine { Id = Guid.NewGuid(), Name = "KUKA-R2" };
        _context.Machines.Add(robot);
        await _context.SaveChangesAsync();
        var ticket = new MaintenanceTicket
        {
            Title = "Emergency: KUKA Robot Collision on Axis 2",
            Description = "Impact sensor triggered during welding fixture movement",
            MachineId = robot.Id,
            ResponsibleDepartment = "Robotics",
            IsLineStop = true
        };

        var result = await _controller.CreateTicket(TestSupport.Body<CreateTicketRequest>(ticket));
        var created = Assert.IsType<CreatedAtActionResult>(result.Result);
        var createdTicket = Assert.IsType<MaintenanceTicket>(created.Value);

        Assert.True(createdTicket.IsEscalated);
        // The rule escalates onto the matrix level of the dedicated engineer (L2 by default); the target is that
        // level's, resolved for the station (no dedication here).
        Assert.Equal(2, createdTicket.EscalationLevel);
        Assert.StartsWith("Responsible engineer", createdTicket.EscalationTarget);
        Assert.Equal(EscalationHandoverState.HandOff, createdTicket.EscalationHandoverState);
        Assert.Contains("Robot collision detected", createdTicket.EscalationReason);
        // Nobody captured telemetry: the ticket has none (it used to get a made-up "PLC RUN at nominal values" one).
        Assert.Null(createdTicket.TelemetrySnapshot);
    }

    [Fact]
    public async Task CreateTicket_StoresTheCallersTelemetrySnapshot_AndInventsNone()
    {
        var press = new Machine { Id = Guid.NewGuid(), Name = "Press 4" };
        _context.Machines.Add(press);
        await _context.SaveChangesAsync();

        async Task<MaintenanceTicket> Create(MaintenanceTicket ticket) =>
            Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await _controller.CreateTicket(TestSupport.Body<CreateTicketRequest>(ticket))).Result).Value);

        Assert.Null((await Create(new MaintenanceTicket { Title = "E-stop", MachineId = press.Id })).TelemetrySnapshot);
        Assert.Null((await Create(new MaintenanceTicket { Title = "E-stop", MachineId = press.Id, TelemetrySnapshot = "  " })).TelemetrySnapshot);
        const string captured = "{\"capturedAt\":\"2026-11-17T08:00:00Z\",\"metrics\":{\"CycleTimeMs\":1510}}";
        Assert.Equal(captured, (await Create(new MaintenanceTicket { Title = "Slow cycle", MachineId = press.Id, TelemetrySnapshot = captured })).TelemetrySnapshot);
        Assert.DoesNotContain(await _context.MaintenanceTickets.AsNoTracking().Select(t => t.TelemetrySnapshot).ToListAsync(),
            snapshot => snapshot != null && snapshot.Contains("Plc_State", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EscalateTicket_SupportsHandoverStates_NotificationAndParallelWork()
    {
        var ticket = await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Spindle bearing thermal drift",
            Status = "InProgress",
            ResponsibleDepartment = "Mechanical"
        });

        var request = new EscalateTicketRequest(
            Reason: "Needs secondary vibration analysis by OEM specialist",
            EscalatedBy: "Gabor Varga",
            HandoverState: EscalationHandoverState.ParallelWork,
            Target: "OEMSupport"
        );

        var actionResult = await _controller.EscalateTicket(ticket.Id, request);
        var okResult = Assert.IsType<OkObjectResult>(actionResult);
        var updated = Assert.IsType<MaintenanceTicket>(okResult.Value);

        Assert.True(updated.IsEscalated);
        Assert.Equal(EscalationHandoverState.ParallelWork, updated.EscalationHandoverState);
        Assert.Equal("OEMSupport", updated.EscalationTarget);
        Assert.Equal("Gabor Varga", updated.EscalatedBy);
    }

    private async Task AddUserAsync(string name)
    {
        _context.AuthUsers.Add(new AuthUser { Id = "usr-" + Guid.NewGuid().ToString("N")[..8], Name = name, Email = $"{Guid.NewGuid():N}@heimdall.local", Role = Heimdall.Contracts.Security.HeimdallRoles.Technician });
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task ReserveTicket_AllowsTechnicianToReserveOpenTicket()
    {
        await AddUserAsync("Zoltan Nemeth");
        var ticket = await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Conveyor belt tension adjustment",
            Status = "Open",
            ResponsibleDepartment = "Assy"
        });

        var result = await _controller.ReserveTicket(ticket.Id, new ReserveTicketRequest("Zoltan Nemeth"));
        var okResult = Assert.IsType<OkObjectResult>(result);
        var updated = Assert.IsType<MaintenanceTicket>(okResult.Value);

        Assert.Equal("Zoltan Nemeth", updated.ReservedBy);
        Assert.Equal("Zoltan Nemeth", updated.AssignedTo);
        Assert.Equal("Open", updated.Status);
    }

    /// <summary>
    /// A Closed ticket is not reserved, picked up or set pending (each used to reassign or silently reopen it):
    /// 409 TicketAlreadyClosed, nothing changes; after an explicit reopen the actions work again.
    /// </summary>
    [Fact]
    public async Task AssignmentActions_OnAClosedTicket_AreRefused_UntilItIsReopened()
    {
        await AddUserAsync("Zoltan Nemeth");
        var ticket = await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Closed spindle fault",
            Status = "Closed",
            AssignedTo = "Ada",
            ResponsibleDepartment = "Assy"
        });

        static void AssertAlreadyClosed(IActionResult result)
        {
            var refused = Assert.IsType<ObjectResult>(result);
            Assert.Equal(StatusCodes.Status409Conflict, refused.StatusCode);
            Assert.Equal(ErrorCode.TicketAlreadyClosed, Assert.IsType<ApiError>(refused.Value).Code);
        }
        AssertAlreadyClosed(await _controller.ReserveTicket(ticket.Id, new ReserveTicketRequest("Mallory")));
        AssertAlreadyClosed(await _controller.QrPickupTicket(ticket.Id, new QrPickupRequest("Mallory")));
        AssertAlreadyClosed(await _controller.SetPending(ticket.Id, new SetPendingRequest(PendingReason.Parts, "x")));

        var stored = await _context.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id);
        Assert.Equal(("Closed", "Ada", null), (stored.Status, stored.AssignedTo, stored.ReservedBy));
        Assert.Null(stored.QrScannedAt);

        // Reopened by a status change, it can be reserved again.
        Assert.IsType<NoContentResult>(await _controller.UpdateStatus(ticket.Id, "Open"));
        Assert.IsType<OkObjectResult>(await _controller.ReserveTicket(ticket.Id, new ReserveTicketRequest("Zoltan Nemeth")));
    }

    [Fact]
    public async Task QrPickupTicket_SetsStartedAtAndCalculatesReactionTime()
    {
        await AddUserAsync("Peter Kovacs");
        var ticket = await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "SMT Feeder jam on lane 4",
            Status = "Open",
            ResponsibleDepartment = "SMT",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-12)
        });

        var result = await _controller.QrPickupTicket(ticket.Id, new QrPickupRequest("Peter Kovacs"));
        var okResult = Assert.IsType<OkObjectResult>(result);
        var updated = Assert.IsType<MaintenanceTicket>(okResult.Value);

        Assert.Equal("InProgress", updated.Status);
        Assert.NotNull(updated.QrScannedAt);
        Assert.NotNull(updated.StartedAt);
        Assert.Equal("Peter Kovacs", updated.AssignedTo);
        Assert.NotNull(updated.ReactionTimeMinutes);
        Assert.True(updated.ReactionTimeMinutes >= 11.9);
    }

    /// <summary>
    /// Reserve and QR pick-up apply the assignee rule of create and update (an unknown name is refused with 400 and
    /// changes nothing) and record the hand-over in the history, as an update does.
    /// </summary>
    [Fact]
    public async Task ReserveAndQrPickup_RefuseAnUnknownTechnician_AndRecordTheHandOver()
    {
        await AddUserAsync("Zoltan Nemeth");
        await AddUserAsync("Peter Kovacs");
        var ticket = await _repository.CreateAsync(new MaintenanceTicket { Title = "Hand-over", Status = "Open", AssignedTo = "Zoltan Nemeth" });

        Assert.IsType<BadRequestObjectResult>(await _controller.ReserveTicket(ticket.Id, new ReserveTicketRequest("Mallory")));
        Assert.IsType<BadRequestObjectResult>(await _controller.QrPickupTicket(ticket.Id, new QrPickupRequest("Mallory")));
        var unchanged = await _context.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id);
        Assert.Equal(("Open", "Zoltan Nemeth", null), (unchanged.Status, unchanged.AssignedTo, unchanged.ReservedBy));

        Assert.IsType<OkObjectResult>(await _controller.ReserveTicket(ticket.Id, new ReserveTicketRequest("Peter Kovacs")));
        Assert.IsType<OkObjectResult>(await _controller.QrPickupTicket(ticket.Id, new QrPickupRequest("Zoltan Nemeth")));
        var stored = await _context.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id);
        using var history = System.Text.Json.JsonDocument.Parse(stored.ChangeHistory!);
        var handOvers = history.RootElement.EnumerateArray().Where(e => e.GetProperty("field").GetString() == "assignedTo")
            .Select(e => (e.GetProperty("oldValue").GetString(), e.GetProperty("newValue").GetString(), e.GetProperty("note").GetString())).ToArray();
        Assert.Equal(new (string?, string?, string?)[] { ("Zoltan Nemeth", "Peter Kovacs", "Handed over"), ("Peter Kovacs", "Zoltan Nemeth", "Handed over") }, handOvers);
    }

    /// <summary>
    /// A QR pick-up of a ticket already in progress (a second technician taking over) keeps the first start and its
    /// reaction time; one of a Resolved ticket reopens it like a status change (ResolvedAt kept) and records it.
    /// </summary>
    [Fact]
    public async Task QrPickupTicket_KeepsTheFirstStart_AndRecordsTheStatusChange()
    {
        var started = DateTimeOffset.UtcNow.AddMinutes(-115);
        var inProgress = await _repository.CreateAsync(new MaintenanceTicket { Title = "Taken over", Status = "Open", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-120) });
        var resolvedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        var resolved = await _repository.CreateAsync(new MaintenanceTicket { Title = "Came back", Status = "Open", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-60) });
        foreach (var t in await _context.MaintenanceTickets.ToListAsync())
        {
            if (t.Id == inProgress.Id) (t.Status, t.StartedAt, t.ReactionTimeMinutes) = ("InProgress", started, 5);
            else (t.Status, t.StartedAt, t.ReactionTimeMinutes, t.ResolvedAt) = ("Resolved", started, 5, resolvedAt);
        }
        await _context.SaveChangesAsync();

        Assert.IsType<OkObjectResult>(await _controller.QrPickupTicket(inProgress.Id, new QrPickupRequest(null!)));
        Assert.IsType<OkObjectResult>(await _controller.QrPickupTicket(resolved.Id, new QrPickupRequest(null!)));

        var a = await _context.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == inProgress.Id);
        Assert.Equal((started, 5d), (a.StartedAt!.Value, a.ReactionTimeMinutes!.Value));
        Assert.NotNull(a.QrScannedAt);
        Assert.True(string.IsNullOrEmpty(a.ChangeHistory) || !a.ChangeHistory.Contains("\"status\""));

        var b = await _context.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == resolved.Id);
        Assert.Equal(("InProgress", started, 5d, resolvedAt), (b.Status, b.StartedAt!.Value, b.ReactionTimeMinutes!.Value, b.ResolvedAt!.Value));
        using var history = System.Text.Json.JsonDocument.Parse(b.ChangeHistory!);
        var entry = Assert.Single(history.RootElement.EnumerateArray(), e => e.GetProperty("field").GetString() == "status");
        Assert.Equal(("Resolved", "InProgress"), (entry.GetProperty("oldValue").GetString(), entry.GetProperty("newValue").GetString()));
    }

    [Fact]
    public async Task StoppageStats_CalculatesWeeklyStoppageAndDepartmentBreakdown()
    {
        var machineId = Guid.NewGuid();
        var machine = new Machine
        {
            Id = machineId,
            Name = "Milling CNC 01",
            CustomIdentifier = "CNC-01"
        };
        _context.Machines.Add(machine);
        await _context.SaveChangesAsync();

        // Ticket 1: Process Engineering line stop
        await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Tool fracture",
            MachineId = machineId,
            IsLineStop = true,
            LineStopDurationMinutes = 45.0,
            ResponsibleDepartment = "ProcessEngineering",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2)
        });

        // Ticket 2: IT network outage line stop
        await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "MES switch failure",
            MachineId = machineId,
            IsLineStop = true,
            LineStopDurationMinutes = 30.0,
            ResponsibleDepartment = "IT",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        });

        var statsResult = await _controller.GetStoppageStats();
        var okResult = Assert.IsType<OkObjectResult>(statsResult.Result);
        var stats = Assert.IsType<StoppageStatsResponse>(okResult.Value);

        Assert.Equal(75.0, stats.TotalStoppageMinutesThisWeek);
        Assert.Equal(2, stats.TotalLineStopIncidents);
        Assert.Equal(2, stats.DepartmentBreakdown.Count);

        var procEng = stats.DepartmentBreakdown.FirstOrDefault(d => d.Department == "ProcessEngineering");
        Assert.NotNull(procEng);
        Assert.Equal(45.0, procEng.StoppageMinutes);

        var it = stats.DepartmentBreakdown.FirstOrDefault(d => d.Department == "IT");
        Assert.NotNull(it);
        Assert.Equal(30.0, it.StoppageMinutes);
    }

    [Fact]
    public async Task SetPending_SupportsExtendedReasons_SignOffAndCustom()
    {
        var ticket = await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Safety guard light curtain replacement",
            Status = "InProgress"
        });

        var result = await _controller.SetPending(ticket.Id, new SetPendingRequest(
            PendingReason.SignOff,
            "Awaiting EHS officer safety sign-off before restart"
        ));
        var okResult = Assert.IsType<OkObjectResult>(result);
        var updated = Assert.IsType<MaintenanceTicket>(okResult.Value);

        Assert.Equal("Pending", updated.Status);
        Assert.Equal(PendingReason.SignOff, updated.PendingReason);
        Assert.Equal("Awaiting EHS officer safety sign-off before restart", updated.PendingDetails);
    }

    [Fact]
    public async Task GetTicketsByDepartment_FiltersCorrectly()
    {
        await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "Vision inspection lighting fault",
            ResponsibleDepartment = "Vision"
        });
        await _repository.CreateAsync(new MaintenanceTicket
        {
            Title = "MES barcoding scanner timeout",
            ResponsibleDepartment = "MES"
        });

        var result = await _controller.GetTicketsByDepartment("Vision");
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var tickets = Assert.IsAssignableFrom<System.Collections.Generic.IEnumerable<MaintenanceTicket>>(okResult.Value);

        Assert.Single(tickets);
        Assert.Equal("Vision inspection lighting fault", tickets.First().Title);
    }
}
