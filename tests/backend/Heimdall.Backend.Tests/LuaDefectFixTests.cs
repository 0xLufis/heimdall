using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Fixes of the Lua defects found while writing docs/api/LUA_REFERENCE.md (2026-11-23 list, round r6): each test
/// failed before its fix.
/// </summary>
public class LuaDefectFixTests
{
    private static AppDbContext NewDb(string name, string? tenant = null) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options) { CurrentOrganizationId = tenant };

    private static DbPlantDataProvider Provider(AppDbContext db) =>
        new(db, new MachineGroupRepository(db), new MaintenanceTicketRepository(db), NullLogger<DbPlantDataProvider>.Instance);

    // ------------------------------------------------------------------ #4 telemetry buffer key

    [Theory]
    [InlineData(null)]
    [InlineData("org-a")]
    public async Task Telemetry_FindsTheSeriesByCustomIdentifierAndName(string? tenant)
    {
        var dbName = $"lua-telemetry-key-{Guid.NewGuid():N}";
        var machineId = Guid.NewGuid();
        var identifier = $"L01-CNC-{Guid.NewGuid():N}"[..20];
        await using (var seed = NewDb(dbName))
        {
            seed.Machines.Add(new Machine { Id = machineId, Name = $"Mill {machineId:N}", CustomIdentifier = identifier, OrganizationId = "org-a", Status = "running" });
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(dbName, tenant);
        var provider = Provider(db);
        // Ingestion writes the series under the station's id.
        await provider.EmitTelemetryAsync(machineId.ToString(), "temperature", 71.5);

        Assert.Equal(71.5, await provider.GetLatestTelemetryValueAsync(identifier, "temperature"));
        Assert.Equal(71.5, await provider.GetLatestTelemetryValueAsync($"Mill {machineId:N}", "temperature"));
        Assert.Single(await provider.GetTelemetryHistoryAsync(identifier, "temperature", 5));

        // A point a script emits under the identifier lands in the same series.
        var result = await new LuaScriptEngine(provider).ExecuteAsync(
            $"telemetry.emit('{identifier}', 'temperature', 72.5); return telemetry.get_latest('{machineId}', 'temperature')");
        Assert.True(result.Success, result.Error);
        Assert.Equal(72.5, result.ReturnValue);
        Assert.Equal(2, (await provider.GetTelemetryHistoryAsync(machineId.ToString(), "temperature", 5)).Count);
    }

    [Fact]
    public async Task Telemetry_AnotherTenantsStationStaysInvisibleByIdentifier()
    {
        var dbName = $"lua-telemetry-key-{Guid.NewGuid():N}";
        var machineId = Guid.NewGuid();
        var identifier = $"L02-{Guid.NewGuid():N}"[..16];
        await using (var seed = NewDb(dbName))
        {
            seed.Machines.Add(new Machine { Id = machineId, Name = "Press", CustomIdentifier = identifier, OrganizationId = "org-a", Status = "running" });
            await seed.SaveChangesAsync();
            await Provider(seed).EmitTelemetryAsync(machineId.ToString(), "pressure", 3.0);
        }

        await using var other = NewDb(dbName, "org-b");
        Assert.Null(await Provider(other).GetLatestTelemetryValueAsync(identifier, "pressure"));
        Assert.Null(await Provider(other).GetLatestTelemetryValueAsync(machineId.ToString(), "pressure"));
    }

    // ------------------------------------------------------------------ #6 nil status / reason

    [Fact]
    public async Task Tickets_NilStatusOrReason_AnswersFalseInsteadOfFailingTheRun()
    {
        var dbName = $"lua-nil-args-{Guid.NewGuid():N}";
        var ticketId = Guid.NewGuid();
        await using (var seed = NewDb(dbName))
        {
            seed.MaintenanceTickets.Add(new MaintenanceTicket { Id = ticketId, Title = "Leak", Status = "Open", Priority = "High", IssueType = "Maintenance" });
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(dbName);
        var result = await new LuaScriptEngine(Provider(db)).ExecuteAsync($@"
local a = tickets.update_status('{ticketId}', nil)
local b = tickets.update_status('{ticketId}', '  ')
local c = tickets.escalate('{ticketId}', nil)
local d = tickets.escalate('{ticketId}', '')
return {{ a = a, b = b, c = c, d = d }}");

        Assert.True(result.Success, result.Error);
        var returned = Assert.IsType<Dictionary<string, object?>>(result.ReturnValue);
        Assert.All(new[] { "a", "b", "c", "d" }, key => Assert.Equal(false, returned[key]));
        await using var check = NewDb(dbName);
        var ticket = await check.MaintenanceTickets.SingleAsync(t => t.Id == ticketId);
        Assert.Equal("Open", ticket.Status);
        Assert.False(ticket.IsEscalated);
    }

    // ------------------------------------------------------------------ #8 process_change runs the '*' handlers too

    [Fact]
    public async Task ProcessChange_RunsTheMetricHandlersAndTheWildcardHandlers()
    {
        var result = await new LuaScriptEngine(new InMemoryPlantDataProvider()).ExecuteAsync(@"
local calls = {}
telemetry.on_change('temperature', function(e) calls[#calls + 1] = 'specific:' .. e.metric end)
telemetry.on_change('*', function(e) calls[#calls + 1] = 'any:' .. e.metric end)
telemetry.process_change('m1', 'temperature', 1, 2)
telemetry.process_change('m1', 'pressure', 1, 2)
return table.concat(calls, ',')");

        Assert.True(result.Success, result.Error);
        Assert.Equal("specific:temperature,any:temperature,any:pressure", result.ReturnValue);
    }

    // ------------------------------------------------------------------ #17 optional numeric arguments

    [Fact]
    public async Task NumericArguments_AreOptional_WithTheDocumentedDefaults()
    {
        var provider = new InMemoryPlantDataProvider();
        var ticket = await provider.CreateTicketAsync(new MaintenanceTicket { Title = "t", Status = "Open", Priority = "High", IssueType = "Maintenance", CreatedAt = DateTimeOffset.UtcNow });
        for (var i = 1; i <= 25; i++) await provider.EmitTelemetryAsync("m-opt", "load", i);

        var result = await new LuaScriptEngine(provider).ExecuteAsync($@"
local h = telemetry.get_history('m-opt', 'load')
local avg = telemetry.moving_average({{ 1, 2, 3, 4 }})
local spike = telemetry.detect_spike(100, {{ 1, 2, 3, 2, 1 }})
local sla = tickets.check_sla('{ticket.Id}')
return {{ count = #h, avg = avg, spike = spike.is_spike, allowed = sla.allowed_hours }}");

        Assert.True(result.Success, result.Error);
        var returned = Assert.IsType<Dictionary<string, object?>>(result.ReturnValue);
        Assert.Equal(20.0, returned["count"]);       // count default 20
        Assert.Equal(2.5, returned["avg"]);          // window default: all values
        Assert.Equal(true, returned["spike"]);       // sensitivity default 2.5
        Assert.Equal(4.0, returned["allowed"]);      // max_hours default: by priority (High = 4)
    }

    [Fact]
    public async Task NumericArguments_OfTheWrongType_StillFailTheRun()
    {
        var result = await new LuaScriptEngine(new InMemoryPlantDataProvider()).ExecuteAsync("return telemetry.moving_average({ 1, 2 }, 'two')");
        Assert.False(result.Success);
    }

    // ------------------------------------------------------------------ #20 escalate checks schedule targets

    [Fact]
    public async Task Escalate_OutsideTheScheduleTargets_IsRefused_EvenWithoutARunAsUser()
    {
        var dbName = $"lua-escalate-targets-{Guid.NewGuid():N}";
        var inside = Guid.NewGuid();
        var outside = Guid.NewGuid();
        var ticketId = Guid.NewGuid();
        await using (var seed = NewDb(dbName))
        {
            seed.Machines.AddRange(new Machine { Id = inside, Name = "Inside", Status = "running" }, new Machine { Id = outside, Name = "Outside", Status = "running" });
            seed.MaintenanceTickets.Add(new MaintenanceTicket { Id = ticketId, Title = "Leak", Status = "Open", Priority = "High", IssueType = "Maintenance", MachineId = outside });
            await seed.SaveChangesAsync();
        }

        var access = new Heimdall.Infrastructure.Services.LuaAccess.LuaRunAccess();
        access.Confine(new[] { inside }, Array.Empty<Guid>());   // a confined run of a script without a run-as user (not enforced)
        await using var db = NewDb(dbName);
        var provider = new DbPlantDataProvider(db, new MachineGroupRepository(db), new MaintenanceTicketRepository(db), NullLogger<DbPlantDataProvider>.Instance, access: access);

        Assert.False(await provider.EscalateTicketAsync(ticketId, "overdue", "LuaAutomation"));
        Assert.Contains(access.Refusals, r => r.Contains("tickets.escalate", StringComparison.Ordinal));
        await using var check = NewDb(dbName);
        Assert.False((await check.MaintenanceTickets.SingleAsync(t => t.Id == ticketId)).IsEscalated);
    }

    // ------------------------------------------------------------------ #7 ticket changes from Lua are broadcast

    [Fact]
    public async Task TicketStatusChangeAndEscalation_FromLua_SendTheRestEvents()
    {
        var dbName = $"lua-ticket-broadcast-{Guid.NewGuid():N}";
        var ticketId = Guid.NewGuid();
        await using (var seed = NewDb(dbName))
        {
            seed.MaintenanceTickets.Add(new MaintenanceTicket { Id = ticketId, Title = "Leak", Status = "Open", Priority = "High", IssueType = "Maintenance", OrganizationId = "org-a" });
            await seed.SaveChangesAsync();
        }

        var hub = new TestHubContext();
        var cache = new Heimdall.Backend.Api.Services.CacheService(
            new Microsoft.Extensions.Caching.Distributed.MemoryDistributedCache(Microsoft.Extensions.Options.Options.Create(new Microsoft.Extensions.Caching.Memory.MemoryDistributedCacheOptions())),
            new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()), NullLogger<Heimdall.Backend.Api.Services.CacheService>.Instance);
        var broadcaster = new Heimdall.Backend.Api.Services.Tickets.TicketChangeBroadcaster(hub, cache);
        await using var db = NewDb(dbName);
        var provider = new DbPlantDataProvider(db, new MachineGroupRepository(db), new MaintenanceTicketRepository(db), NullLogger<DbPlantDataProvider>.Instance,
            ticketChanges: broadcaster);

        var result = await new LuaScriptEngine(provider).ExecuteAsync(
            $"return {{ tickets.update_status('{ticketId}', 'InProgress'), tickets.escalate('{ticketId}', 'overdue') }}");

        Assert.True(result.Success, result.Error);
        var client = hub.TestClients.TestClient;
        Assert.All(hub.TestClients.Audiences, a => Assert.Equal($"Groups:org:org-a,{Heimdall.Backend.Api.Hubs.MaintenanceHubGroups.PlatformAdminGroup}", a));
        Assert.Contains(client.StatusChanges, c => c.Id == ticketId && c.Status == "InProgress");
        Assert.Equal(2, client.UpdatedTickets.Count(t => t.Id == ticketId));   // after the status change and after the escalation
    }

    // ------------------------------------------------------------------ #5 sla_hours is not invented

    [Fact]
    public async Task TicketTable_ReportsTheStoredSlaDueTime_NotAnInventedEightHours()
    {
        var dbName = $"lua-sla-{Guid.NewGuid():N}";
        var created = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);
        var withDue = Guid.NewGuid();
        var withoutDue = Guid.NewGuid();
        await using (var seed = NewDb(dbName))
        {
            seed.MaintenanceTickets.AddRange(
                new MaintenanceTicket { Id = withDue, Title = "a", Status = "Open", Priority = "Critical", IssueType = "Maintenance", CreatedAt = created, SlaDueAt = created.AddHours(12) },
                new MaintenanceTicket { Id = withoutDue, Title = "b", Status = "Open", Priority = "Low", IssueType = "Maintenance", CreatedAt = created });
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb(dbName);
        var result = await new LuaScriptEngine(Provider(db)).ExecuteAsync($@"
local a = tickets.get('{withDue}')
local b = tickets.get('{withoutDue}')
local c = tickets.create({{ title = 'new', priority = 'High' }})
return {{ a_hours = a.sla_hours, a_due = a.sla_due_at, b_hours = b.sla_hours, b_due = b.sla_due_at, c_hours = c.sla_hours }}");

        Assert.True(result.Success, result.Error);
        var returned = Assert.IsType<Dictionary<string, object?>>(result.ReturnValue);
        Assert.Equal(12.0, returned["a_hours"]);
        Assert.Equal(created.AddHours(12).ToString("o"), returned["a_due"]);
        Assert.False(returned.ContainsKey("b_hours") && returned["b_hours"] != null);   // no due time: nil, not 8
        Assert.False(returned.ContainsKey("b_due") && returned["b_due"] != null);
        Assert.Equal(24.0, returned["c_hours"]);   // the High target of the default TicketSlaPolicy, set on create
    }

    [Theory]
    [InlineData("tickets.create({ title = 'x', sla_hours = 4 })")]
    [InlineData("tickets.trigger_preventive_maintenance('m', 'r', { sla_hours = 24 })")]
    public async Task SlaHoursOption_IsRefused_InsteadOfSilentlyDropped(string call)
    {
        var result = await new LuaScriptEngine(new InMemoryPlantDataProvider()).ExecuteAsync(call);
        Assert.False(result.Success);
        Assert.Contains("sla_hours is not supported", result.Error, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ #3 UI extension targets

    [Fact]
    public async Task UiTargets_AreTheRenderedZones_AndAnUnknownTargetIsRefused()
    {
        var result = await new LuaScriptEngine(new InMemoryPlantDataProvider()).ExecuteAsync(@"
local ok = {
  ui.register_badge({ id = 'b.ticket', target = 'ticket' }),
  ui.register_badge({ id = 'b.telemetry', target = 'telemetry' }),
  ui.register_banner({ id = 'b.dashboard', message = 'hello' }),
  ui.register_action({ id = 'b.sidebar', target = 'sidebar' }),
  ui.register_badge({ id = 'b.machine' })
}
local refused = ui.register_badge({ id = 'b.typo', target = 'workbench' })
return { ok = ok, refused = refused, unknown = #ui.get_extensions('workbench') }");

        Assert.True(result.Success, result.Error);
        var returned = Assert.IsType<Dictionary<string, object?>>(result.ReturnValue);
        Assert.All(Assert.IsAssignableFrom<IEnumerable<object?>>(returned["ok"]), v => Assert.Equal(true, v));
        Assert.Equal(false, returned["refused"]);
        Assert.Equal(0.0, returned["unknown"]);
        Assert.Equal(
            new[] { Heimdall.Shared.Lua.Models.LuaUiTargetZone.TicketDetails, Heimdall.Shared.Lua.Models.LuaUiTargetZone.LiveTelemetry, Heimdall.Shared.Lua.Models.LuaUiTargetZone.DashboardOverview,
                    Heimdall.Shared.Lua.Models.LuaUiTargetZone.SidebarMenu, Heimdall.Shared.Lua.Models.LuaUiTargetZone.MachineDetails },
            result.UiExtensions.Select(e => e.TargetZone));
    }

    // ------------------------------------------------------------------ #9 a UI action applies only its handler's writes

    [Fact]
    public async Task UiAction_RecordsTheTopLevelsWrites_AndAppliesOnlyTheHandlers()
    {
        var dbName = $"lua-ui-action-{Guid.NewGuid():N}";
        var machineId = Guid.NewGuid();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IMachineGroupRepository>(sp => new MachineGroupRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<Heimdall.Shared.Lua.Bridge.ILuaPlantDataProvider, DbPlantDataProvider>();
        await using var provider = services.BuildServiceProvider();
        await using (var seed = NewDb(dbName))
        {
            seed.Machines.Add(new Machine { Id = machineId, Name = "Press", Status = "running" });
            await seed.SaveChangesAsync();
        }

        var lua = new Heimdall.Backend.Api.Services.LuaAutomationService(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<Heimdall.Backend.Api.Services.LuaAutomationService>.Instance);
        await lua.CreateScriptAsync(new LuaScriptRecord
        {
            Name = "ui",
            TriggerType = LuaScriptTriggerType.UiExtension,
            IsActive = true,
            Code = $@"
machines.update_status('{machineId}', 'top-level-write')
ui.register_action({{ id = 'fix.inspect', title = 'Inspect', target = 'machine', handler = function(ctx)
  machines.set_property('{machineId}', 'inspected', true)
  return 'ok'
end }})"
        });
        Assert.Single(await lua.GetUiExtensionsAsync());

        var result = await lua.InvokeUiActionAsync("fix.inspect", new Dictionary<string, object?> { ["machine_id"] = machineId.ToString() });

        Assert.NotNull(result);
        Assert.True(result!.Success, result.Error);
        Assert.Equal("ok", result.ReturnValue);
        await using var check = NewDb(dbName);
        var machine = await check.Machines.SingleAsync(m => m.Id == machineId);
        Assert.Equal("running", machine.Status);                                  // the top level's write: recorded, not applied
        Assert.Contains("inspected", machine.Metadata!.RootElement.GetRawText(), StringComparison.Ordinal);   // the handler's: applied
    }
}
