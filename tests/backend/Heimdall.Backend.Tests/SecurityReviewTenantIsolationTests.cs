using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Heimdall.Backend.Api.Dtos;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Cross-tenant access by id (2026-11 security review): a tenant caller who knows another organization's
/// GUIDs must get 404 / nothing, never the other organization's rows.
/// </summary>
public class SecurityReviewTenantIsolationTests
{
    private static (TestDbContextFactory Factory, ClientPc Own, ClientPc Foreign) TwoTenants(string prefix)
    {
        var factory = TestSupport.NewFactory(prefix);
        var own = new ClientPc { Id = Guid.NewGuid(), Name = "PC-A", Hostname = "PC-A", MacAddress = "02:00:00:00:00:0A", MachineIdentifier = "m-a", OrganizationId = "org-a" };
        var foreign = new ClientPc { Id = Guid.NewGuid(), Name = "PC-B", Hostname = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        using var db = factory.CreateDbContext();
        db.ClientPcs.AddRange(own, foreign);
        db.SaveChanges();
        return (factory, own, foreign);
    }

    private static AppDbContext Scoped(TestDbContextFactory factory, string? organizationId)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = organizationId;
        return db;
    }

    [Fact]
    public async Task DiagnosticSnapshots_OfAnotherOrganizationsClientPc_AreNotReadable()
    {
        var (factory, _, foreign) = TwoTenants("snapshots");
        var snapshot = new DiagnosticSnapshot
        {
            Id = Guid.NewGuid(),
            ClientPcId = foreign.Id,
            Hostname = "PC-B",
            SnapshotPayloadJson = "{\"secret\":true}",
            PayloadHashSha256 = "x",
            OrganizationId = "org-b"
        };
        // A snapshot stamped with the wrong organization (an older platform-admin capture) must not leak either.
        var misStamped = new DiagnosticSnapshot
        {
            Id = Guid.NewGuid(),
            ClientPcId = foreign.Id,
            Hostname = "PC-B",
            SnapshotPayloadJson = "{}",
            PayloadHashSha256 = "y",
            OrganizationId = "org-a"
        };
        await using (var db = factory.CreateDbContext())
        {
            db.DiagnosticSnapshots.AddRange(snapshot, misStamped);
            await db.SaveChangesAsync();
        }

        await using var tenant = Scoped(factory, "org-a");
        var repository = new ControllerRepository(tenant);
        Assert.Null(await repository.GetSnapshotByIdAsync(snapshot.Id));
        Assert.Null(await repository.GetSnapshotByIdAsync(misStamped.Id));
        Assert.Empty(await repository.GetSnapshotsByClientPcIdAsync(foreign.Id));

        var controller = new DiagnosticSnapshotController(repository, NullLogger<DiagnosticSnapshotController>.Instance)
            .As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
#if HEIMDALL_DEV
        // The raw dump is a debug feature (dev builds only).
        Assert.IsType<NotFoundObjectResult>(await controller.GetRawDump(snapshot.Id));
#endif

        await using var owner = Scoped(factory, "org-b");
        Assert.NotNull(await new ControllerRepository(owner).GetSnapshotByIdAsync(snapshot.Id));
        Assert.Equal(2, (await new ControllerRepository(owner).GetSnapshotsByClientPcIdAsync(foreign.Id)).Count);
    }

    [Fact]
    public async Task MachineComponents_OfAnotherOrganizationsMachine_AreNeitherReadableNorSwappable()
    {
        var factory = TestSupport.NewFactory("components");
        var ownMachine = new Machine { Id = Guid.NewGuid(), Name = "ST-A", OrganizationId = "org-a" };
        var foreignMachine = new Machine { Id = Guid.NewGuid(), Name = "ST-B", OrganizationId = "org-b" };
        var foreignComponent = new MachineComponent { Id = Guid.NewGuid(), MachineId = foreignMachine.Id, Name = "Drive", FunctionalSlotIdentifier = "=A1-K1" };
        var history = new ComponentPartHistory { Id = Guid.NewGuid(), ComponentId = foreignComponent.Id, MachineId = foreignMachine.Id, SwappedByUserId = "u-b" };
        var ownPart = new HardwareComponent { Id = Guid.NewGuid(), Name = "Spare drive", OrganizationId = "org-a" };
        await using (var db = factory.CreateDbContext())
        {
            db.Machines.AddRange(ownMachine, foreignMachine);
            db.MachineComponents.Add(foreignComponent);
            db.ComponentPartHistories.Add(history);
            db.InventoryItems.Add(ownPart);
            await db.SaveChangesAsync();
        }

        await using var tenant = Scoped(factory, "org-a");
        var bridge = new Heimdall.Infrastructure.Services.ComponentInventoryBridge(tenant);
        Assert.Empty(await bridge.GetMachineComponentsAsync(foreignMachine.Id));
        Assert.Null(await bridge.GetComponentByIdAsync(foreignComponent.Id));
        Assert.Empty(await bridge.GetComponentPartHistoryAsync(foreignComponent.Id));

        // A slot of another organization's machine cannot be filled by naming one's own machine.
        var swap = await bridge.AssignPartAsync(new Heimdall.Contracts.Machine.AssignPartToComponentRequestDto
        {
            MachineId = ownMachine.Id,
            ExistingComponentId = foreignComponent.Id,
            PartId = ownPart.Id,
            SwappedByUserId = "u-a"
        });
        Assert.False(swap.Success);
        await using var check = factory.CreateDbContext();
        Assert.Null((await check.MachineComponents.FindAsync(foreignComponent.Id))!.CurrentPartId);

        await using var owner = Scoped(factory, "org-b");
        var ownerBridge = new Heimdall.Infrastructure.Services.ComponentInventoryBridge(owner);
        Assert.Single(await ownerBridge.GetMachineComponentsAsync(foreignMachine.Id));
        Assert.Single(await ownerBridge.GetComponentPartHistoryAsync(foreignComponent.Id));
    }

    private static Microsoft.AspNetCore.Http.HttpContextAccessor RequestScopedTo(string? scope, string role = HeimdallRoles.Operator)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = TestSupport.Caller(scope, "u-caller", role) };
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = scope ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
        return new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = http };
    }

    [Fact]
    public async Task ReportExports_ContainOnlyTheCallersOrganization()
    {
        var (factory, _, _) = TwoTenants("exports");
        await using (var db = factory.CreateDbContext())
        {
            db.InventoryItems.AddRange(
                new HardwareComponent { Id = Guid.NewGuid(), Name = "Part-A", OrganizationId = "org-a" },
                new HardwareComponent { Id = Guid.NewGuid(), Name = "Part-B", OrganizationId = "org-b" });
            await db.SaveChangesAsync();
        }

        string Feed(object feed) => System.Text.Json.JsonSerializer.Serialize(feed);
        var tenant = new Heimdall.Backend.Api.Services.ReportExportService(NullLogger<Heimdall.Backend.Api.Services.ReportExportService>.Instance, factory, RequestScopedTo("org-a"));
        var machines = Feed(await tenant.GetODataMachinesAsync());
        Assert.Contains("Part-A", machines);
        Assert.DoesNotContain("Part-B", machines);
        var controllers = Feed(await tenant.GetODataTelemetryAsync());
        Assert.Contains("PC-A", controllers);
        Assert.DoesNotContain("PC-B", controllers);

        using var workbook = new ClosedXML.Excel.XLWorkbook(new MemoryStream(await tenant.ExportControllersTelemetryWorkbookAsync()));
        var cells = string.Join("|", workbook.Worksheets.First().CellsUsed().Select(c => c.GetString()));
        Assert.Contains("PC-A", cells);
        Assert.DoesNotContain("PC-B", cells);

        var admin = new Heimdall.Backend.Api.Services.ReportExportService(NullLogger<Heimdall.Backend.Api.Services.ReportExportService>.Instance, factory, RequestScopedTo(null));
        Assert.Contains("PC-B", Feed(await admin.GetODataTelemetryAsync()));
    }

    [Fact]
    public async Task LuaRunsOfATenantUser_SeeAndChangeOnlyTheCallersOrganization()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        services.AddLogging();
        var dbName = $"lua_tenant_{Guid.NewGuid():N}";
        Microsoft.Extensions.DependencyInjection.EntityFrameworkServiceCollectionExtensions.AddDbContext<AppDbContext>(services,
            o => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(o, dbName));
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<IMachineGroupRepository, MachineGroupRepository>(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<IMaintenanceTicketRepository, MaintenanceTicketRepository>(services);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<Heimdall.Shared.Lua.Bridge.ILuaPlantDataProvider, Heimdall.Infrastructure.Services.DbPlantDataProvider>(services);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var foreign = new Machine { Id = Guid.NewGuid(), Name = "ST-B", CustomIdentifier = "ST-B", OrganizationId = "org-b", Status = "active" };
        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(scope.ServiceProvider);
            db.Machines.AddRange(new Machine { Id = Guid.NewGuid(), Name = "ST-A", CustomIdentifier = "ST-A", OrganizationId = "org-a", Status = "active" }, foreign);
            await db.SaveChangesAsync();
        }
        var scopeFactory = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(provider);

        var tenant = new Heimdall.Backend.Api.Services.LuaAutomationService(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.LuaAutomationService>.Instance,
            httpContextAccessor: RequestScopedTo("org-a"));
        var listed = await tenant.TestExecuteAsync("return #machines.list()", dryRun: false);
        Assert.True(listed.Success, listed.Error);
        Assert.Equal(1.0, Convert.ToDouble(listed.ReturnValue));
        var write = await tenant.TestExecuteAsync($"return machines.update_status('{foreign.Id}', 'stopped', 'x')", dryRun: false);
        Assert.True(write.Success, write.Error);
        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(scope.ServiceProvider);
            Assert.Equal("active", (await db.Machines.FindAsync(foreign.Id))!.Status);
        }

        // Without a request (telemetry ingestion) and for platform administrators the run stays unscoped.
        var background = new Heimdall.Backend.Api.Services.LuaAutomationService(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.LuaAutomationService>.Instance);
        Assert.Equal(2.0, Convert.ToDouble((await background.TestExecuteAsync("return #machines.list()", dryRun: false)).ReturnValue));
        var admin = new Heimdall.Backend.Api.Services.LuaAutomationService(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.LuaAutomationService>.Instance,
            httpContextAccessor: RequestScopedTo(null));
        Assert.Equal(2.0, Convert.ToDouble((await admin.TestExecuteAsync("return #machines.list()", dryRun: false)).ReturnValue));
    }

    [Fact]
    public async Task Plugins_CannotBePushedToAnotherOrganizationsAgentsOrMachines()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var dbName = $"plugin_tenant_{Guid.NewGuid():N}";
        Microsoft.Extensions.DependencyInjection.EntityFrameworkServiceCollectionExtensions.AddDbContext<AppDbContext>(services,
            o => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(o, dbName));
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var foreignPc = new ClientPc { Id = Guid.NewGuid(), Name = "PC-B", Hostname = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        var foreignMachine = new Machine { Id = Guid.NewGuid(), Name = "ST-B", OrganizationId = "org-b", Controllers = { foreignPc } };
        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(scope.ServiceProvider);
            db.Machines.Add(foreignMachine);
            await db.SaveChangesAsync();
        }
        var scopeFactory = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(provider);
        var signer = Heimdall.Infrastructure.Security.CommandSigner.FromEnvironment(allowTemporaryKey: true, NullLogger.Instance);
        Heimdall.Backend.Api.Services.Plugins.PluginService Service(string? scope) =>
            new(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.Plugins.PluginService>.Instance, signer, httpContextAccessor: RequestScopedTo(scope));
        await Service(null).RegisterAndSignPluginAsync(
            new Heimdall.Contracts.Plugins.PluginManifest { PluginId = "p", Name = "P", Version = "1.0.0", Entrypoint = "main.py" },
            new Dictionary<string, string> { ["main.py"] = "print(1)" });

        Assert.Null(await Service("org-a").PushPluginToAgentAsync("p", foreignPc.Id));
        Assert.Empty(await Service("org-a").PushPluginToMachineAsync("p", foreignMachine.Id));
        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(scope.ServiceProvider);
            Assert.Empty(db.QueuedAgentCommands);
        }

        Assert.NotNull(await Service("org-b").PushPluginToAgentAsync("p", foreignPc.Id));
    }

    [Fact]
    public async Task Plugins_ArePushedToSharedClientPcs_OnlyByPlatformAdministrators()
    {
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        var dbName = $"plugin_shared_{Guid.NewGuid():N}";
        Microsoft.Extensions.DependencyInjection.EntityFrameworkServiceCollectionExtensions.AddDbContext<AppDbContext>(services,
            o => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(o, dbName));
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        // An auto-registered PC has no organisation: every tenant sees it, none may install code on it.
        var sharedPc = new ClientPc { Id = Guid.NewGuid(), Name = "PC-G", Hostname = "PC-G", MacAddress = "02:00:00:00:00:0D", MachineIdentifier = "m-g" };
        var ownPc = new ClientPc { Id = Guid.NewGuid(), Name = "PC-A", Hostname = "PC-A", MacAddress = "02:00:00:00:00:0A", MachineIdentifier = "m-a", OrganizationId = "org-a" };
        var sharedMachine = new Machine { Id = Guid.NewGuid(), Name = "ST-G", Controllers = { sharedPc, ownPc } };
        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(scope.ServiceProvider);
            db.Machines.Add(sharedMachine);
            await db.SaveChangesAsync();
        }
        var scopeFactory = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Microsoft.Extensions.DependencyInjection.IServiceScopeFactory>(provider);
        var signer = Heimdall.Infrastructure.Security.CommandSigner.FromEnvironment(allowTemporaryKey: true, NullLogger.Instance);
        Heimdall.Backend.Api.Services.Plugins.PluginService Service(string? scope) =>
            new(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.Plugins.PluginService>.Instance, signer, httpContextAccessor: RequestScopedTo(scope));
        await Service(null).RegisterAndSignPluginAsync(
            new Heimdall.Contracts.Plugins.PluginManifest { PluginId = "p", Name = "P", Version = "1.0.0", Entrypoint = "main.py" },
            new Dictionary<string, string> { ["main.py"] = "print(1)" });

        Assert.Null(await Service("org-a").PushPluginToAgentAsync("p", sharedPc.Id));
        Assert.Null(await Service(Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel).PushPluginToAgentAsync("p", sharedPc.Id));
        // A machine push of the tenant reaches its own controller only.
        var machinePush = await Service("org-a").PushPluginToMachineAsync("p", sharedMachine.Id);
        using (var scope = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.CreateScope(provider))
        {
            var db = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<AppDbContext>(scope.ServiceProvider);
            Assert.Equal(new[] { ownPc.Id }, db.QueuedAgentCommands.Select(c => c.ClientPcId).ToArray());
            Assert.Equal(db.QueuedAgentCommands.Select(c => c.Id).ToArray(), machinePush.ToArray());
        }

        // Platform scope alone is not enough for a PC without an organisation (the plant director): system administrators only.
        Assert.Null(await new Heimdall.Backend.Api.Services.Plugins.PluginService(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.Plugins.PluginService>.Instance, signer,
            httpContextAccessor: RequestScopedTo(null, HeimdallRoles.PlantDirector)).PushPluginToAgentAsync("p", sharedPc.Id));
        Assert.NotNull(await new Heimdall.Backend.Api.Services.Plugins.PluginService(scopeFactory, NullLogger<Heimdall.Backend.Api.Services.Plugins.PluginService>.Instance, signer,
            httpContextAccessor: RequestScopedTo(null, HeimdallRoles.SystemAdmin)).PushPluginToAgentAsync("p", sharedPc.Id));
    }

    [Fact]
    public async Task PluginCatalogue_BelongsToTheRegisteringOrganization_AndPlatformPluginsAreReadOnlyForTenants()
    {
        var (factory, own, foreign) = TwoTenants("plugin-catalogue");
        var contexts = new List<AppDbContext>();
        Heimdall.Backend.Api.Services.Plugins.PluginService Service(string? scope)
        {
            var db = Scoped(factory, scope);
            contexts.Add(db);
            return new(db, NullLogger<Heimdall.Backend.Api.Services.Plugins.PluginService>.Instance);
        }
        static Heimdall.Contracts.Plugins.PluginManifest Manifest(string id, string version = "1.0.0") =>
            new() { PluginId = id, Name = id, Version = version, Entrypoint = "main.py" };
        Dictionary<string, string> Files(string body) => new() { ["main.py"] = body };
        try
        {
            await Service("org-b").RegisterAndSignPluginAsync(Manifest("acme.scanner"), Files("org_b_code"));
            await Service(null).RegisterAndSignPluginAsync(Manifest("platform.tool"), Files("platform_code"));
            var tenant = Service("org-a");

            // Another organisation's plugin is invisible; a platform plugin is listed and readable.
            Assert.Equal(new[] { "platform.tool" }, (await tenant.ListPluginsAsync()).Select(m => m.PluginId));
            Assert.Null(await tenant.GetPluginBundleAsync("acme.scanner"));
            Assert.NotNull(await tenant.GetPluginBundleAsync("platform.tool"));

            // Neither replaced (B's next push would install A's code) nor deleted.
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenant.RegisterAndSignPluginAsync(Manifest("acme.scanner", "9.9.9"), Files("org_a_code")));
            Assert.False(await tenant.DeletePluginAsync("acme.scanner"));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenant.RegisterAndSignPluginAsync(Manifest("platform.tool", "9.9.9"), Files("org_a_code")));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenant.DeletePluginAsync("platform.tool"));
            Assert.Equal("org_b_code", (await Service("org-b").GetPluginBundleAsync("acme.scanner"))!.Files["main.py"]);
            Assert.Equal("platform_code", (await Service(null).GetPluginBundleAsync("platform.tool"))!.Files["main.py"]);
            // A user without an organisation registers nothing.
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => Service(Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel)
                .RegisterAndSignPluginAsync(Manifest("orphan"), Files("x")));

            // The tenant's own plugin: its organisation's, replaced and deleted by it.
            await tenant.RegisterAndSignPluginAsync(Manifest("a.tool"), Files("a1"));
            await tenant.RegisterAndSignPluginAsync(Manifest("a.tool", "2.0.0"), Files("a2"));
            await using (var check = factory.CreateDbContext())
            {
                var owners = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToDictionaryAsync(check.PluginPackages, p => p.PluginId, p => p.OrganizationId);
                Assert.Equal("org-a", owners["a.tool"]);
                Assert.Equal("org-b", owners["acme.scanner"]);
                Assert.Null(owners["platform.tool"]);
            }

            // Pushes: own and platform plugins to own PCs; an organisation's plugin never reaches another organisation's PC,
            // also not through a platform administrator.
            Assert.NotNull(await tenant.PushPluginToAgentAsync("platform.tool", own.Id));
            Assert.NotNull(await tenant.PushPluginToAgentAsync("a.tool", own.Id));
            Assert.Null(await tenant.PushPluginToAgentAsync("acme.scanner", own.Id));
            Assert.Null(await Service(null).PushPluginToAgentAsync("acme.scanner", own.Id));
            Assert.NotNull(await Service(null).PushPluginToAgentAsync("acme.scanner", foreign.Id));

            // A platform administrator's replacement keeps the owner.
            await Service(null).RegisterAndSignPluginAsync(Manifest("acme.scanner", "1.1.0"), Files("org_b_code_fixed"));
            await using (var check = factory.CreateDbContext())
            {
                Assert.Equal("org-b", (await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(check.PluginPackages, p => p.PluginId == "acme.scanner")).OrganizationId);
            }
            Assert.True(await tenant.DeletePluginAsync("a.tool"));
        }
        finally
        {
            foreach (var db in contexts) await db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Tickets_OfATenantCaller_BelongToItsOrganizationAndLinkOnlyItsOwnRows()
    {
        var (factory, ownPc, foreignPc) = TwoTenants("tickets");
        var foreignMachine = new Machine { Id = Guid.NewGuid(), Name = "ST-B", OrganizationId = "org-b" };
        await using (var db = factory.CreateDbContext())
        {
            db.Machines.Add(foreignMachine);
            await db.SaveChangesAsync();
        }

        await using var tenant = Scoped(factory, "org-a");
        var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(tenant), new TestHubContext(), new FakeMemoryCacheService());
        var http = RequestScopedTo("org-a").HttpContext!;
        controller.ControllerContext = new ControllerContext { HttpContext = http };

        // Over-posted organization and a nested machine graph of another organization are not taken.
        var smuggled = new MaintenanceTicket
        {
            Title = "Leak",
            Priority = "Low",
            OrganizationId = "org-b",
            TicketNumber = "B-0001",
            Machine = new Machine { Id = Guid.NewGuid(), Name = "Injected", OrganizationId = "org-b" }
        };
        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await controller.CreateTicket(TestSupport.Body<CreateTicketRequest>(smuggled))).Result).Value);
        Assert.Equal("org-a", created.OrganizationId);
        Assert.NotEqual("B-0001", created.TicketNumber);
        await using (var check = factory.CreateDbContext())
        {
            Assert.False(await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(check.Machines, m => m.Name == "Injected"));
        }

        Assert.IsType<BadRequestObjectResult>((await controller.CreateTicket(new CreateTicketRequest { Title = "x", MachineId = foreignMachine.Id })).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateTicket(new CreateTicketRequest { Title = "x", ClientPcId = foreignPc.Id })).Result);
        Assert.IsType<CreatedAtActionResult>((await controller.CreateTicket(new CreateTicketRequest { Title = "ok", ClientPcId = ownPc.Id })).Result);

        var update = new UpdateTicketRequest { Id = created.Id, Title = created.Title, Priority = created.Priority, MachineId = foreignMachine.Id };
        Assert.IsType<BadRequestObjectResult>(await controller.UpdateTicket(created.Id, update));
    }

    [Fact]
    public async Task ClientPcCreatedByATenant_BelongsToItsOrganization_WithoutOverPostedBindings()
    {
        var (factory, _, _) = TwoTenants("pc-create");
        await using var tenant = Scoped(factory, "org-a");
        var controller = new ClientPcController(new ControllerRepository(tenant), NullLogger<ClientPcController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = RequestScopedTo("org-a").HttpContext! }
        };
        var result = await controller.CreateClientPc(new ClientPc
        {
            Name = "PC-NEW",
            Hostname = "PC-NEW",
            MacAddress = "02:00:00:00:00:0C",
            OrganizationId = "org-b",
            CertificateThumbprint = "STOLEN",
            PendingCommands = { new QueuedAgentCommand { Id = Guid.NewGuid(), Type = "UPDATE_CONFIG", Payload = "{}", OrganizationId = "org-b" } }
        });
        var created = Assert.IsType<ClientPc>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
        Assert.Equal("org-a", created.OrganizationId);
        Assert.Null(created.CertificateThumbprint);
        await using var check = factory.CreateDbContext();
        Assert.Empty(check.QueuedAgentCommands);
    }

    [Fact]
    public async Task SharedClientPc_IsReadOnlyForTenants_ItsOwnAndPlatformAdministratorsChangeIt()
    {
        var (factory, own, foreign) = TwoTenants("pc-shared-write");
        var shared = new ClientPc { Id = Guid.NewGuid(), Name = "PC-G", Hostname = "PC-G", MacAddress = "02:00:00:00:00:0D", MachineIdentifier = "m-g" };
        await using (var db = factory.CreateDbContext())
        {
            db.ClientPcs.Add(shared);
            await db.SaveChangesAsync();
        }
        ClientPcController Controller(AppDbContext db, string? scope) =>
            new(new ControllerRepository(db), NullLogger<ClientPcController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = RequestScopedTo(scope).HttpContext! }
            };
        var rogueVnc = new Heimdall.Contracts.Inventory.RemoteAccessEndpointDto { Host = "10.9.9.9", Port = 6080 };

        await using (var tenant = Scoped(factory, "org-a"))
        {
            var controller = Controller(tenant, "org-a");
            // Readable (shared row), but neither renamed, re-pointed, cleared nor deleted by a tenant; and no remote
            // session to it (the remote-access answer the gateway relays from is refused).
            Assert.Equal(403, Assert.IsType<ObjectResult>((await controller.GetRemoteAccess(shared.Id)).Result).StatusCode);
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.UpdateClientPc(shared.Id, new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Name = "mine" }));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.SetVncEndpoint(shared.Id, rogueVnc));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.ClearVncEndpoint(shared.Id));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.DeleteClientPc(shared.Id));
            // Another organisation's PC stays invisible; the caller's own PC is changed as before.
            Assert.IsType<NotFoundResult>(await controller.UpdateClientPc(foreign.Id, new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Name = "mine" }));
            Assert.IsType<NotFoundResult>(await controller.DeleteClientPc(foreign.Id));
            Assert.IsType<OkObjectResult>((await controller.SetVncEndpoint(own.Id, rogueVnc)).Result);
            Assert.IsType<NoContentResult>(await controller.UpdateClientPc(own.Id, new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Name = "PC-A2" }));
        }
        await using (var check = factory.CreateDbContext())
        {
            var stored = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.SingleAsync(check.ClientPcs, p => p.Id == shared.Id);
            Assert.Equal("PC-G", stored.Name);
            Assert.Null(Heimdall.Contracts.Inventory.ComponentLinkResolver.ResolveVnc(stored.SystemMetadata));
        }

        // The 403 the API answers for the refusal.
        var refusal = new Microsoft.AspNetCore.Mvc.Filters.ExceptionContext(
            new Microsoft.AspNetCore.Mvc.ActionContext(new Microsoft.AspNetCore.Http.DefaultHttpContext(), new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()), new List<Microsoft.AspNetCore.Mvc.Filters.IFilterMetadata>())
        { Exception = new TenantWriteDeniedException("read-only") };
        new Heimdall.Backend.Api.Security.TenantWriteDeniedExceptionFilter().OnException(refusal);
        Assert.Equal(403, Assert.IsType<ObjectResult>(refusal.Result).StatusCode);

        await using (var platform = Scoped(factory, null))
        {
            var controller = Controller(platform, null);
            Assert.IsType<OkObjectResult>((await controller.SetVncEndpoint(shared.Id, rogueVnc)).Result);
            Assert.IsType<NoContentResult>(await controller.UpdateClientPc(shared.Id, new Heimdall.Backend.Api.Dtos.ClientPcUpdateDto { Name = "PC-G2" }));
            Assert.IsType<NoContentResult>(await controller.DeleteClientPc(shared.Id));
        }
    }

    [Fact]
    public async Task CopiaCloudSync_UpdatesOnlyTheCallersSoftwareAssets_AndLocalTrackingNeedsEndpointConfig()
    {
        var factory = TestSupport.NewFactory("copia");
        var foreignAsset = new SoftwareAsset { Id = Guid.NewGuid(), Name = "PLC-B-REPO", Version = "v1", OrganizationId = "org-b" };
        await using (var db = factory.CreateDbContext())
        {
            db.SoftwareAssets.Add(foreignAsset);
            await db.SaveChangesAsync();
        }

        var service = new Heimdall.Backend.Api.Services.CopiaIntegrationService(NullLogger<Heimdall.Backend.Api.Services.CopiaIntegrationService>.Instance, factory,
            httpContextAccessor: RequestScopedTo("org-a"));
        var tracked = await service.TrackLocalPlcChangeAsync("PLC-B-REPO", "repos/plc-b", "main", Array.Empty<string>());
        await service.SyncLocalRepoToCopiaCloudAsync(tracked.SyncId, "user-pat-123", "eng@org-a.example");
        await using (var check = factory.CreateDbContext())
        {
            Assert.Equal("v1", (await check.SoftwareAssets.FindAsync(foreignAsset.Id))!.Version);
        }

        string? Policy(string action) => typeof(CopiaController).GetMethod(action)!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Policy;
        Assert.Equal(AuthorizationPolicies.EndpointConfigManagement, Policy(nameof(CopiaController.TrackLocalPlcChange)));
        Assert.Equal(AuthorizationPolicies.EndpointConfigManagement, Policy(nameof(CopiaController.IngestCurrentConfig)));
    }

    [Fact]
    public async Task DelegationBinding_OfAnotherOrganizationsMachine_CannotBeRemoved()
    {
        var factory = TestSupport.NewFactory("bindings");
        var foreignMachine = new Machine { Id = Guid.NewGuid(), Name = "ST-B", OrganizationId = "org-b" };
        var recipe = new DelegationRecipe { Id = Guid.NewGuid(), Name = "Night shift" };
        var binding = new MachineDelegationBinding { Id = Guid.NewGuid(), MachineId = foreignMachine.Id, DelegationRecipeId = recipe.Id };
        await using (var db = factory.CreateDbContext())
        {
            db.Machines.Add(foreignMachine);
            db.DelegationRecipes.Add(recipe);
            db.MachineDelegationBindings.Add(binding);
            await db.SaveChangesAsync();
        }

        await using var tenant = Scoped(factory, "org-a");
        Assert.False(await new Heimdall.Infrastructure.Services.DelegationRecipeService(tenant).UnbindRecipeFromMachineAsync(binding.Id));
        await using var owner = Scoped(factory, "org-b");
        Assert.True(await new Heimdall.Infrastructure.Services.DelegationRecipeService(owner).UnbindRecipeFromMachineAsync(binding.Id));
    }

    [Fact]
    public async Task DiagnosticSnapshot_TakenByAPlatformAdministrator_BelongsToTheClientPcsOrganization()
    {
        var (factory, _, foreign) = TwoTenants("snapshot-owner");
        await using var admin = Scoped(factory, null);
        var snapshot = await new ControllerRepository(admin).CreateDiagnosticSnapshotAsync(foreign.Id, "u-admin", "Admin", orgId: "org-a");
        Assert.Equal("org-b", snapshot.OrganizationId);
        Assert.All(admin.AgentEvents.Local, e => Assert.Equal("org-b", e.OrganizationId));
        Assert.All(admin.QueuedAgentCommands.Local, c => Assert.Equal("org-b", c.OrganizationId));
    }
}
