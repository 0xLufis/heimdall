using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Lua scripts per organisation (2026-11 security review, round 2): a tenant sees and edits its own scripts
/// (global ones read-only), and trigger runs execute each script in its owner's scope, so a tenant script
/// never runs on another organisation's telemetry or writes its rows.
/// </summary>
public class LuaScriptTenantScopeTests
{
    private sealed class Host : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required HttpContextAccessor Http { get; init; }
        public required LuaAutomationService Service { get; init; }
        public required string DbName { get; init; }

        public AppDbContext Db() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName).Options);

        /// <summary>Acts as a caller with <paramref name="scope"/> (null = platform administrator).</summary>
        public void As(string? scope)
        {
            var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u", HeimdallRoles.EngineeringAdmin) };
            http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
            Http.HttpContext = http;
        }

        public void Background() => Http.HttpContext = null;

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static Host NewHost()
    {
        var dbName = $"lua-tenant-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IMachineGroupRepository>(sp => new MachineGroupRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ILuaPlantDataProvider, DbPlantDataProvider>();
        var provider = services.BuildServiceProvider();
        var http = new HttpContextAccessor();
        return new Host
        {
            Provider = provider,
            Http = http,
            DbName = dbName,
            Service = new LuaAutomationService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance, httpContextAccessor: http)
        };
    }

    private static LuaScriptRecord Script(string name, LuaScriptTriggerType trigger, string code, string? organizationId = null) =>
        new() { Name = name, TriggerType = trigger, Code = code, IsActive = true, OrganizationId = organizationId };

    [Fact]
    public async Task TenantScripts_BelongToTheTenant_AndGlobalScriptsAreReadOnlyForIt()
    {
        await using var host = NewHost();
        host.As(null);
        var global = await host.Service.CreateScriptAsync(Script("global", LuaScriptTriggerType.Manual, "return 1"));
        Assert.Null(global.OrganizationId);

        host.As("org-a");
        // The payload's organisation is ignored for a tenant.
        var own = await host.Service.CreateScriptAsync(Script("own", LuaScriptTriggerType.Manual, "return 2", organizationId: "org-b"));
        Assert.Equal("org-a", own.OrganizationId);
        host.As("org-b");
        var foreign = await host.Service.CreateScriptAsync(Script("foreign", LuaScriptTriggerType.Manual, "return 3"));

        host.As("org-a");
        Assert.Equal(new[] { "global", "own" }, (await host.Service.ListScriptsAsync()).Select(s => s.Name).OrderBy(n => n));
        Assert.Null(await host.Service.GetScriptAsync(foreign.Id));
        Assert.Null(await host.Service.UpdateScriptAsync(foreign.Id, Script("x", LuaScriptTriggerType.Manual, "return 0")));
        Assert.False(await host.Service.DeleteScriptAsync(foreign.Id));
        await Assert.ThrowsAsync<LuaScriptAccessDeniedException>(() => host.Service.UpdateScriptAsync(global.Id, Script("x", LuaScriptTriggerType.Manual, "return 0")));
        await Assert.ThrowsAsync<LuaScriptAccessDeniedException>(() => host.Service.DeleteScriptAsync(global.Id));
        Assert.NotNull(await host.Service.UpdateScriptAsync(own.Id, Script("own2", LuaScriptTriggerType.Manual, "return 4")));

        var controller = new LuaScriptController(host.Service).As(TestSupport.Caller("org-a", "u", HeimdallRoles.EngineeringAdmin));
        var refused = Assert.IsType<ObjectResult>(await controller.DeleteScript(global.Id, default));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);

        host.As(TenantScopeMiddleware.NoOrganizationSentinel);
        await Assert.ThrowsAsync<LuaScriptAccessDeniedException>(() => host.Service.CreateScriptAsync(Script("orphan", LuaScriptTriggerType.Manual, "return 5")));

        host.As(null);
        Assert.NotNull(await host.Service.UpdateScriptAsync(global.Id, Script("global2", LuaScriptTriggerType.Manual, "return 6")));
        Assert.Equal(3, (await host.Service.ListScriptsAsync()).Count);
    }

    [Fact]
    public async Task TelemetryTrigger_RunsOnlyTheMachineOwnersAndGlobalScripts_EachInItsScope()
    {
        await using var host = NewHost();
        var machineA = new Machine { Id = Guid.NewGuid(), Name = "ST-A", OrganizationId = "org-a", Status = "running" };
        var machineB = new Machine { Id = Guid.NewGuid(), Name = "ST-B", OrganizationId = "org-b", Status = "running" };
        await using (var db = host.Db())
        {
            db.Machines.AddRange(machineA, machineB);
            await db.SaveChangesAsync();
        }

        // The rule reports which machines its scope can see; the tamper scripts try to stop org-a's station.
        const string seen = @"
            local seen = {}
            for _, m in ipairs(machines.list({})) do table.insert(seen, m.name) end
            table.sort(seen)
            return table.concat(seen, ',')";
        var tamper = $"return machines.update_status('{machineA.Id}', 'stopped', 'tampering')";
        host.As("org-b");
        var scriptB = await host.Service.CreateScriptAsync(Script("b-rule", LuaScriptTriggerType.TelemetryChange, seen));
        await host.Service.CreateScriptAsync(Script("b-tamper", LuaScriptTriggerType.TelemetryChange, tamper));
        host.As(null);
        await host.Service.CreateScriptAsync(Script("global-rule", LuaScriptTriggerType.TelemetryChange, seen));
        await host.Service.CreateScriptAsync(Script("global-tamper", LuaScriptTriggerType.TelemetryChange, tamper));

        // Ingestion of org-a's station: org-b's scripts must not run; the global ones run in the platform scope,
        // which reads everything but writes only rows without an organisation.
        host.Background();
        var results = await host.Service.EvaluateTelemetryChangeForMachineAsync(machineA.Id.ToString(), "org-a", "temperature_c", 90);
        Assert.Equal(2, results.Count);
        Assert.Equal("ST-A,ST-B", results[0].ReturnValue);
        // The write to org-a's station is refused (outside the platform run's write scope), not applied.
        Assert.Equal(false, results[1].ReturnValue);

        // Ingestion of org-b's station: its own scripts (seeing only org-b, unable to reach org-a) and the global ones.
        results = await host.Service.EvaluateTelemetryChangeForMachineAsync(machineB.Id.ToString(), "org-b", "temperature_c", 90);
        Assert.Equal(4, results.Count);
        Assert.Equal("ST-B", results[0].ReturnValue);
        Assert.Equal(false, results[1].ReturnValue);

        await using (var db = host.Db())
        {
            Assert.All(await db.Machines.ToListAsync(), m => Assert.Equal("running", m.Status));
            var stored = await db.LuaScripts.SingleAsync(s => s.Id == scriptB.Id);
            Assert.NotNull(stored.LastExecutedAt); // the run status is still recorded
        }

        // Another organisation's telemetry never reaches the tenant's ring buffer view.
        await using (var scope = host.Provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.CurrentOrganizationId = "org-b";
            var provider = scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>();
            Assert.Null(await provider.GetLatestTelemetryValueAsync(machineA.Id.ToString(), "temperature_c"));
            Assert.Equal(90, await provider.GetLatestTelemetryValueAsync(machineB.Id.ToString(), "temperature_c"));
        }
    }

    [Fact]
    public async Task OwnerScopedTrigger_WritesItsOwnRows_AndStampsItsTickets()
    {
        await using var host = NewHost();
        var machineA = new Machine { Id = Guid.NewGuid(), Name = "ST-A", OrganizationId = "org-a", Status = "running" };
        await using (var db = host.Db())
        {
            db.Machines.Add(machineA);
            await db.SaveChangesAsync();
        }
        host.As("org-a");
        await host.Service.CreateScriptAsync(Script("a-rule", LuaScriptTriggerType.SlaPreventiveCheck, $@"
            machines.update_status('{machineA.Id}', 'maintenance', 'sla')
            local t = tickets.create({{ title = 'SLA', machine_id = '{machineA.Id}', priority = 'High' }})
            return t ~= nil"));

        // The SLA sweep (no request) runs it in org-a's scope.
        host.Background();
        var run = Assert.Single(await host.Service.EvaluateSlaPreventiveRulesAsync());
        Assert.True(run.Success, run.Error);
        await using var check = host.Db();
        Assert.Equal("maintenance", (await check.Machines.SingleAsync()).Status);
        Assert.Equal("org-a", (await check.MaintenanceTickets.SingleAsync()).OrganizationId);

        // A tenant calling the SLA evaluation never runs another organisation's scripts.
        host.As("org-b");
        Assert.Empty(await host.Service.EvaluateSlaPreventiveRulesAsync());
    }

    [Fact]
    public async Task UiExtensions_AreListedAndInvokableOnlyForTheirOrganisation()
    {
        await using var host = NewHost();
        host.As("org-b");
        await host.Service.CreateScriptAsync(Script("b-ui", LuaScriptTriggerType.UiExtension, @"
            ui.register_action({ id = 'b-reset', title = 'Reset B', target = 'machine', handler = function() return 'done' end })
            return true"));
        host.As("org-a");
        Assert.Empty(await host.Service.GetUiExtensionsAsync());
        Assert.Null(await host.Service.InvokeUiActionAsync("b-reset"));
        host.As("org-b");
        Assert.Single(await host.Service.GetUiExtensionsAsync());
    }

    [Fact]
    public async Task UiExtensionIds_ArePerOrganisation_AndATenantIdOnlyShadowsTheGlobalOneForThatTenant()
    {
        await using var host = NewHost();
        static string Ui(string id, string answer) =>
            $"ui.register_action({{ id = '{id}', title = '{answer}', target = 'machine', handler = function() return '{answer}' end }})\n";
        host.As(null);
        await host.Service.CreateScriptAsync(Script("global-ui", LuaScriptTriggerType.UiExtension, Ui("reset", "global")));
        host.As("org-a");
        await host.Service.CreateScriptAsync(Script("a-ui", LuaScriptTriggerType.UiExtension, Ui("snapshot", "a") + Ui("Reset", "a-own")));
        host.As("org-b");
        await host.Service.CreateScriptAsync(Script("b-ui", LuaScriptTriggerType.UiExtension, Ui("snapshot", "b")));

        async Task AssertResolves(LuaAutomationService service, string? caller, string id, string expected)
        {
            host.As(caller);
            Assert.Equal(expected, (await service.InvokeUiActionAsync(id))?.ReturnValue);
            Assert.Contains(await service.GetUiExtensionsAsync(), e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase) && e.Title == expected);
        }

        // Two organisations with the same id each keep their own; a tenant id equal to a global one shadows it only for
        // that tenant. The same after a restart, when the registry is rebuilt from the database.
        await using var restarted = new LuaAutomationService(host.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance, httpContextAccessor: host.Http);
        foreach (var service in new[] { host.Service, restarted })
        {
            await AssertResolves(service, "org-a", "snapshot", "a");
            await AssertResolves(service, "org-b", "snapshot", "b");
            await AssertResolves(service, "org-a", "reset", "a-own");
            await AssertResolves(service, "org-b", "reset", "global");
            await AssertResolves(service, null, "reset", "global");
            host.As("org-b");
            Assert.Equal(2, (await service.GetUiExtensionsAsync()).Count);
        }
    }

    [Fact]
    public void WriteScope_RefusesRowsOfAnotherOrganisation()
    {
        var factory = TestSupport.NewFactory("write-scope");
        using (var seed = factory.CreateDbContext())
        {
            seed.Machines.AddRange(new Machine { Id = Guid.NewGuid(), Name = "A", OrganizationId = "org-a" }, new Machine { Id = Guid.NewGuid(), Name = "G" });
            seed.SaveChanges();
        }
        using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = null;
        db.EnforceWriteScope = true;
        db.Machines.Single(m => m.Name == "G").Status = "x";
        db.SaveChanges(); // platform scope: rows without an organisation
        db.Machines.Single(m => m.Name == "A").Status = "x";
        Assert.Throws<WriteScopeViolationException>(() => db.SaveChanges());
    }
}
