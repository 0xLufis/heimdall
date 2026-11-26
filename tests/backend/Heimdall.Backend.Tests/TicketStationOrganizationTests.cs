using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review r10, finding 1: tickets raised on a station of an organisation by a caller without a scope of its own (a
/// global Lua script in the platform scope, the development kiosk acting as the platform administrator) were stored
/// without an organisation. Every tenant then saw them as shared tickets, and the shared counter gave them numbers
/// the station's organisation already used (two TKT-000002 on one overview). They now belong to the station's
/// organisation and are numbered from its counter.
/// </summary>
public class TicketStationOrganizationTests
{
    private static AppDbContext Db(string name) => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);

    [Fact]
    public async Task UnscopedCreate_OnAnOrganisationsStation_FilesTheTicketThere_WithTheNextNumberOfThatOrganisation()
    {
        var name = $"tkt-station-org-{Guid.NewGuid():N}";
        var station = new Machine { Id = Guid.NewGuid(), Name = "NV-L1-OP030", OrganizationId = "org-a", Status = "running" };
        await using (var db = Db(name))
        {
            db.Machines.Add(station);
            db.MaintenanceTickets.Add(new MaintenanceTicket { Title = "earlier", OrganizationId = "org-a", MachineId = station.Id });
            await db.SaveChangesAsync();
        }

        await using (var db = Db(name))
        {
            var created = await new MaintenanceTicketRepository(db).CreateAsync(new MaintenanceTicket { Title = "kiosk", MachineId = station.Id });
            Assert.Equal("org-a", created.OrganizationId);
            Assert.Equal("TKT-000002", created.TicketNumber);
        }

        // A user without an organisation (sentinel scope) sees only shared tickets: none of these.
        await using (var db = Db(name))
        {
            db.CurrentOrganizationId = TenantScopeMiddleware.NoOrganizationSentinel;
            Assert.Empty(await db.MaintenanceTickets.ToListAsync());
        }
    }

    [Fact]
    public async Task Create_NamingAnotherOrganisationThanTheStations_IsRefused()
    {
        var name = $"tkt-station-org-{Guid.NewGuid():N}";
        var station = new Machine { Id = Guid.NewGuid(), Name = "ST-A", OrganizationId = "org-a", Status = "running" };
        await using (var db = Db(name))
        {
            db.Machines.Add(station);
            await db.SaveChangesAsync();
        }
        await using (var db = Db(name))
        {
            await Assert.ThrowsAsync<ArgumentException>(() =>
                new MaintenanceTicketRepository(db).CreateAsync(new MaintenanceTicket { Title = "x", MachineId = station.Id, OrganizationId = "org-b" }));
        }
    }

    [Fact]
    public async Task Create_OnASharedStation_KeepsTheCallersOrganisation()
    {
        var name = $"tkt-station-org-{Guid.NewGuid():N}";
        var station = new Machine { Id = Guid.NewGuid(), Name = "SHARED", OrganizationId = null, Status = "running" };
        await using (var db = Db(name))
        {
            db.Machines.Add(station);
            await db.SaveChangesAsync();
        }
        await using (var db = Db(name))
        {
            db.CurrentOrganizationId = "org-b";
            var created = await new MaintenanceTicketRepository(db).CreateAsync(new MaintenanceTicket { Title = "x", MachineId = station.Id, OrganizationId = "org-b" });
            Assert.Equal("org-b", created.OrganizationId);
        }
    }

    [Fact]
    public async Task GlobalScript_OnAStationsTelemetry_FilesItsTicketInTheStationsOrganisation()
    {
        var dbName = $"tkt-station-lua-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IMachineGroupRepository>(sp => new MachineGroupRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ILuaPlantDataProvider, DbPlantDataProvider>();
        await using var provider = services.BuildServiceProvider();
        var http = new HttpContextAccessor();
        var service = new LuaAutomationService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance, httpContextAccessor: http);

        var station = new Machine { Id = Guid.NewGuid(), Name = "NV-L2-OP060", OrganizationId = "org-a", Status = "running" };
        await using (var db = Db(dbName))
        {
            db.Machines.Add(station);
            db.MaintenanceTickets.Add(new MaintenanceTicket { Title = "earlier", OrganizationId = "org-a", MachineId = station.Id });
            await db.SaveChangesAsync();
        }

        // A platform administrator creates the global (organisation-less) watchdog.
        var admin = new DefaultHttpContext { User = TestSupport.Caller(null, "u", HeimdallRoles.SystemAdmin) };
        admin.Items[TenantScopeMiddleware.ScopeItemKey] = TenantScopeMiddleware.UnscopedCacheScope;
        http.HttpContext = admin;
        await service.CreateScriptAsync(new LuaScriptRecord
        {
            Name = "watchdog",
            TriggerType = LuaScriptTriggerType.TelemetryChange,
            IsActive = true,
            Code = $"local t = tickets.create({{ title = '[AUTO] out of limit', machine_id = '{station.Id}', priority = 'High' }}) return t ~= nil"
        });

        // Ingestion (no request) runs it in the platform scope.
        http.HttpContext = null;
        var run = Assert.Single(await service.EvaluateTelemetryChangeForMachineAsync(station.Id.ToString(), "org-a", "temperature_c", 90));
        Assert.True(run.Success, run.Error);

        await using var check = Db(dbName);
        var raised = await check.MaintenanceTickets.SingleAsync(t => t.Title == "[AUTO] out of limit");
        Assert.Equal("org-a", raised.OrganizationId);
        Assert.Equal("TKT-000002", raised.TicketNumber);
    }
}
