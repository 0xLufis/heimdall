using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Assigning an auto-registered (organisation-less) client PC to an organisation, and moving a PC between organisations
/// (<c>PUT api/v1/ClientPc/{id}/organization</c>): system administrators only, audited, the PC's stations, hardware and
/// history move along, and a move that would leave cross-organisation references is refused with 409.
/// </summary>
public class ClientPcOrganizationMoveTests
{
    private static ClientPc Pc(string? organizationId) => new()
    {
        Id = Guid.NewGuid(),
        Name = "IPC-07",
        Hostname = "IPC-07",
        MacAddress = $"02:00:00:00:{Random.Shared.Next(16, 255):X2}:07",
        MachineIdentifier = $"m-{Guid.NewGuid():N}",
        OrganizationId = organizationId
    };

    private static Machine Station(string? organizationId, string name = "ST-1") =>
        new() { Id = Guid.NewGuid(), Name = name, CustomIdentifier = name, OrganizationId = organizationId };

    private static ClientPcController Controller(AppDbContext db) =>
        new ClientPcController(new ControllerRepository(db), NullLogger<ClientPcController>.Instance).As(TestSupport.PlatformAdmin());

    private static async Task<(TestDbContextFactory Factory, ClientPc Pc, Machine Station)> SeedAsync(string? pcOrganization, string? stationOrganization)
    {
        var factory = TestSupport.NewFactory("pc-org-move");
        var pc = Pc(pcOrganization);
        var station = Station(stationOrganization);
        await using var db = factory.CreateDbContext();
        db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "A" }, new AuthOrganization { Id = "org-b", Name = "B" });
        db.ClientPcs.Add(pc);
        db.Machines.Add(station);
        db.StationControllers.Add(new StationController { MachineId = station.Id, ClientPcId = pc.Id });
        await db.SaveChangesAsync();
        return (factory, pc, station);
    }

    [Fact]
    public async Task AssigningAnUnassignedPc_MovesItsStationsHardwareAndHistory_AndIsAudited()
    {
        var (factory, pc, station) = await SeedAsync(null, null);
        var cpu = new PcHardware { Id = Guid.NewGuid(), Name = "CPU", ClientPcId = pc.Id };
        var cpuCore = new PcHardware { Id = Guid.NewGuid(), Name = "Core 0", ParentId = cpu.Id };
        var stationPart = new HardwareComponent { Id = Guid.NewGuid(), Name = "Servo", MachineId = station.Id };
        await using (var db = factory.CreateDbContext())
        {
            db.InventoryItems.AddRange(cpu, cpuCore, stationPart);
            db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), ClientPcId = pc.Id, Source = "AgentLifecycle", Message = "started", Level = "Info" });
            db.QueuedAgentCommands.Add(new QueuedAgentCommand { Id = Guid.NewGuid(), ClientPcId = pc.Id, Type = "PING", Payload = "{}" });
            db.ClientPcMetricMinutes.Add(new ClientPcMetricMinute { ClientPcId = pc.Id, BucketStart = DateTimeOffset.UtcNow.AddMinutes(-1) });
            db.StationTelemetryMinutes.Add(new StationTelemetryMinute { MachineId = station.Id, Metric = "oee_pct", BucketStart = DateTimeOffset.UtcNow.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
        {
            var result = await Controller(db).AssignOrganization(pc.Id, new ClientPcOrganizationRequestDto { OrganizationId = "org-b" }, db);
            var dto = Assert.IsType<ClientPcOrganizationDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.True(dto.Changed);
            Assert.Null(dto.PreviousOrganizationId);
            Assert.Equal([station.Id], dto.MovedStationIds);
            Assert.Equal(3, dto.MovedInventoryItems);
        }

        await using var check = factory.CreateDbContext();
        Assert.Equal("org-b", (await check.ClientPcs.SingleAsync()).OrganizationId);
        Assert.All(await check.InventoryItems.ToListAsync(), i => Assert.Equal("org-b", i.OrganizationId));
        Assert.Equal("org-b", (await check.AgentEvents.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.QueuedAgentCommands.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.ClientPcMetricMinutes.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.StationTelemetryMinutes.SingleAsync()).OrganizationId);
        var audit = await check.AuditLogs.SingleAsync();
        Assert.Equal("ClientPcOrganizationAssigned", audit.Action);
        Assert.Equal(pc.Id.ToString(), audit.EntityId);
        Assert.Equal("u-platform", audit.UserId);
        Assert.Contains("null", audit.OldValuesJson);
        Assert.Contains("org-b", audit.NewValuesJson);

        // The organisation's users now own (and may change) it; another organisation no longer sees it.
        await using var other = factory.CreateDbContext();
        other.CurrentOrganizationId = "org-a";
        Assert.False(await other.ClientPcs.AnyAsync());
        Assert.False(await other.InventoryItems.AnyAsync());
    }

    [Fact]
    public async Task MovingAPc_IntoAnotherOrganisation_IsRefusedWhileItsStationIsInTheOldOrganisationsGroup()
    {
        var (factory, pc, station) = await SeedAsync("org-a", "org-a");
        await using (var db = factory.CreateDbContext())
        {
            var line = new LineMachineGroup { Id = Guid.NewGuid(), Name = "Line 6", OrganizationId = "org-a" };
            db.MachineGroups.Add(line);
            (await db.Machines.SingleAsync()).LineGroupId = line.Id;
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
        {
            var result = await Controller(db).AssignOrganization(pc.Id, new ClientPcOrganizationRequestDto { OrganizationId = "org-b" }, db);
            var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
            var error = Assert.IsType<ApiError>(conflict.Value);
            Assert.Equal(ErrorCode.CrossOrganizationReference, error.Code);
            Assert.Contains("Line 6", error.Details);
        }

        await using var check = factory.CreateDbContext();
        Assert.Equal("org-a", (await check.ClientPcs.SingleAsync()).OrganizationId);
        Assert.Equal("org-a", (await check.Machines.SingleAsync(m => m.Id == station.Id)).OrganizationId);
        Assert.False(await check.AuditLogs.AnyAsync());
    }

    [Fact]
    public async Task MovingAPc_WithoutReferencesLeft_MovesItAndItsStation_AndAuditsTheMove()
    {
        var (factory, pc, station) = await SeedAsync("org-a", "org-a");
        await using (var db = factory.CreateDbContext())
        {
            // Closed tickets stay the old organisation's history and do not block.
            db.MaintenanceTickets.Add(new MaintenanceTicket { Id = Guid.NewGuid(), Title = "old", MachineId = station.Id, Status = "Closed", OrganizationId = "org-a" });
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
        {
            var result = await Controller(db).AssignOrganization(pc.Id, new ClientPcOrganizationRequestDto { OrganizationId = "org-b" }, db);
            Assert.IsType<OkObjectResult>(result.Result);
        }

        await using var check = factory.CreateDbContext();
        Assert.Equal("org-b", (await check.ClientPcs.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.Machines.SingleAsync(m => m.Id == station.Id)).OrganizationId);
        Assert.Equal("org-a", (await check.MaintenanceTickets.SingleAsync()).OrganizationId);
        Assert.Equal("ClientPcOrganizationMoved", (await check.AuditLogs.SingleAsync()).Action);
    }

    [Fact]
    public async Task OpenTicketsCertificatesAndThirdOrganisationStations_BlockTheMove()
    {
        var (factory, pc, station) = await SeedAsync("org-a", "org-a");
        var foreignStation = Station("org-c", "ST-C");
        await using (var db = factory.CreateDbContext())
        {
            db.Machines.Add(foreignStation);
            db.StationControllers.Add(new StationController { MachineId = foreignStation.Id, ClientPcId = pc.Id });
            db.MaintenanceTickets.Add(new MaintenanceTicket { Id = Guid.NewGuid(), Title = "open", MachineId = station.Id, Status = "Open", OrganizationId = "org-a" });
            db.ClientCertificates.Add(new ClientCertificateRecord { ClientPcId = pc.Id, CommonName = "ipc-07", Thumbprint = "AB12", OrganizationId = "org-a" });
            await db.SaveChangesAsync();
        }

        await using (var db = factory.CreateDbContext())
        {
            var outcome = await ClientPcOrganizationMover.MoveAsync(db, pc.Id, "org-b", "u-platform", null);
            Assert.NotNull(outcome);
            Assert.True(outcome.Unchanged);
            Assert.Contains(outcome.Conflicts, c => c.Contains("ST-C") && c.Contains("org-c"));
            Assert.Contains(outcome.Conflicts, c => c.Contains("Open ticket"));
            Assert.Contains(outcome.Conflicts, c => c.Contains("AB12"));
        }

        await using var check = factory.CreateDbContext();
        Assert.Equal("org-a", (await check.ClientPcs.SingleAsync()).OrganizationId);
    }

    [Fact]
    public async Task AssignOrganization_RefusesMissingOrUnknownOrganisations_AndUnknownPcs()
    {
        var (factory, pc, _) = await SeedAsync(null, null);
        await using var db = factory.CreateDbContext();
        var controller = Controller(db);
        Assert.IsType<BadRequestObjectResult>((await controller.AssignOrganization(pc.Id, new ClientPcOrganizationRequestDto { OrganizationId = " " }, db)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.AssignOrganization(pc.Id, new ClientPcOrganizationRequestDto { OrganizationId = "org-x" }, db)).Result);
        Assert.IsType<NotFoundResult>((await controller.AssignOrganization(Guid.NewGuid(), new ClientPcOrganizationRequestDto { OrganizationId = "org-a" }, db)).Result);
        Assert.Null((await db.ClientPcs.SingleAsync()).OrganizationId);
    }

    [Fact]
    public void AssignOrganization_NeedsSystemAdministration()
    {
        var method = typeof(ClientPcController).GetMethod(nameof(ClientPcController.AssignOrganization))!;
        var policies = method.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Select(a => a.Policy).ToList();
        Assert.Equal([AuthorizationPolicies.SystemAdministration], policies);
    }

    [PostgresFact]
    public async Task Move_OnPostgres_RestampsHistoryInOneTransaction()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_pc_org_move");
        await using var dataSource = database.BackendDataSource();
        var pc = Pc(null);
        var station = Station(null);
        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            db.ClientPcs.Add(pc);
            db.Machines.Add(station);
            db.StationControllers.Add(new StationController { MachineId = station.Id, ClientPcId = pc.Id });
            db.InventoryItems.Add(new PcHardware { Id = Guid.NewGuid(), Name = "CPU", ClientPcId = pc.Id });
            db.AgentEvents.Add(new AgentEvent { Id = Guid.NewGuid(), ClientPcId = pc.Id, Source = "AgentLifecycle", Message = "started", Level = "Info" });
            db.QueuedAgentCommands.Add(new QueuedAgentCommand { Id = Guid.NewGuid(), ClientPcId = pc.Id, Type = "PING", Payload = "{}" });
            db.StationTelemetryMinutes.Add(new StationTelemetryMinute { MachineId = station.Id, Metric = "oee_pct", BucketStart = DateTimeOffset.UtcNow.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }

        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            var outcome = await ClientPcOrganizationMover.MoveAsync(db, pc.Id, "org-b", "u-platform", "admin");
            Assert.NotNull(outcome);
            Assert.False(outcome.Unchanged);
        }

        await using var check = ScratchPostgresDatabase.Context(dataSource);
        Assert.Equal("org-b", (await check.ClientPcs.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.Machines.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.InventoryItems.SingleAsync(i => i.Name == "CPU")).OrganizationId);
        Assert.Equal("org-b", (await check.AgentEvents.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.QueuedAgentCommands.SingleAsync()).OrganizationId);
        Assert.Equal("org-b", (await check.StationTelemetryMinutes.SingleAsync()).OrganizationId);
        Assert.Equal("ClientPcOrganizationAssigned", (await check.AuditLogs.SingleAsync()).Action);
    }
}
