using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Caching;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

public class TestMaintenanceClient : IMaintenanceClient
{
    public List<MaintenanceTicket> CreatedTickets { get; } = new();
    public List<MaintenanceTicket> UpdatedTickets { get; } = new();
    public List<Guid> DeletedTickets { get; } = new();
    public List<(Guid Id, string Status)> StatusChanges { get; } = new();

    public Task TicketCreated(MaintenanceTicket ticket)
    {
        CreatedTickets.Add(ticket);
        return Task.CompletedTask;
    }

    public Task TicketUpdated(MaintenanceTicket ticket)
    {
        UpdatedTickets.Add(ticket);
        return Task.CompletedTask;
    }

    public Task TicketDeleted(Guid ticketId)
    {
        DeletedTickets.Add(ticketId);
        return Task.CompletedTask;
    }

    public Task StatusChanged(Guid ticketId, string newStatus)
    {
        StatusChanges.Add((ticketId, newStatus));
        return Task.CompletedTask;
    }

    public Task ReceiveNotification(string message) => Task.CompletedTask;
    public List<Heimdall.Backend.Api.Dtos.TaskBoardChangeDto> TaskBoardChanges { get; } = new();

    public Task TaskBoardChanged(Heimdall.Backend.Api.Dtos.TaskBoardChangeDto change)
    {
        lock (TaskBoardChanges) TaskBoardChanges.Add(change);
        return Task.CompletedTask;
    }
    public List<Heimdall.Backend.Api.Dtos.LuaScriptRunDto> LuaRuns { get; } = new();

    public Task LuaScriptRunFinished(Heimdall.Backend.Api.Dtos.LuaScriptRunDto run)
    {
        lock (LuaRuns) LuaRuns.Add(run);
        return Task.CompletedTask;
    }
    public List<Heimdall.Backend.Api.Services.LuaAccess.LuaAccessRequestDto> LuaAccessRequests { get; } = new();

    public Task LuaAccessRequestChanged(Heimdall.Backend.Api.Services.LuaAccess.LuaAccessRequestDto request)
    {
        lock (LuaAccessRequests) LuaAccessRequests.Add(request);
        return Task.CompletedTask;
    }
    public List<(string Source, IReadOnlyList<Guid>? ItemIds)> InventoryUpdates { get; } = new();

    public Task InventoryUpdated(string source, string hostname, string macAddress, IReadOnlyList<Guid>? itemIds = null)
    {
        InventoryUpdates.Add((source, itemIds));
        return Task.CompletedTask;
    }
    public Task TelemetryReceived(string hostname, string macAddress, object telemetrySummary) => Task.CompletedTask;
    public Task PlcMemoryReceived(string hostname, string machineIdentifier, string amsNetId, string symbolName, object memoryData) => Task.CompletedTask;
    public List<(string StationId, Heimdall.Contracts.Telemetry.StationTelemetryBroadcastDto Kpi)> StationKpis { get; } = new();
    public List<(string StationId, Heimdall.Contracts.Telemetry.StationOscillationBroadcastDto Data)> StationOscillations { get; } = new();

    public Task StationTelemetryReceived(string stationId, Heimdall.Contracts.Telemetry.StationTelemetryBroadcastDto stationKpi)
    {
        StationKpis.Add((stationId, stationKpi));
        return Task.CompletedTask;
    }

    public Task StationOscillationReceived(string stationId, Heimdall.Contracts.Telemetry.StationOscillationBroadcastDto oscillationData)
    {
        StationOscillations.Add((stationId, oscillationData));
        return Task.CompletedTask;
    }

    public List<Heimdall.Contracts.Telemetry.AgentLifecycleBroadcastDto> LifecycleChanges { get; } = new();

    public Task AgentLifecycleChanged(Heimdall.Contracts.Telemetry.AgentLifecycleBroadcastDto lifecycle)
    {
        LifecycleChanges.Add(lifecycle);
        return Task.CompletedTask;
    }

    public List<Heimdall.Contracts.Telemetry.AlertRaisedBroadcastDto> Alerts { get; } = new();

    public Task AlertRaised(Heimdall.Contracts.Telemetry.AlertRaisedBroadcastDto alert)
    {
        lock (Alerts) Alerts.Add(alert);
        return Task.CompletedTask;
    }
}

/// <summary>Hub clients double that records every audience a publisher addressed.</summary>
public class TestHubClients : IHubClients<IMaintenanceClient>
{
    public TestMaintenanceClient TestClient { get; } = new();
    /// <summary>"All", "Group:{name}" or "Groups:{a},{b}" per addressing call, in order.</summary>
    public List<string> Audiences { get; } = new();

    private IMaintenanceClient Record(string audience) { Audiences.Add(audience); return TestClient; }

    public IMaintenanceClient All => Record("All");
    public IMaintenanceClient AllExcept(IReadOnlyList<string> excludedConnectionIds) => Record("All");
    public IMaintenanceClient Client(string connectionId) => Record($"Client:{connectionId}");
    public IMaintenanceClient Clients(IReadOnlyList<string> connectionIds) => Record($"Clients:{string.Join(",", connectionIds)}");
    public IMaintenanceClient Group(string groupName) => Record($"Group:{groupName}");
    public IMaintenanceClient GroupExcept(string groupName, IReadOnlyList<string> excludedConnectionIds) => Record($"Group:{groupName}");
    public IMaintenanceClient Groups(IReadOnlyList<string> groupNames) => Record($"Groups:{string.Join(",", groupNames)}");
    public IMaintenanceClient User(string userId) => Record($"User:{userId}");
    public IMaintenanceClient Users(IReadOnlyList<string> userIds) => Record($"Users:{string.Join(",", userIds)}");
}

public class TestHubContext : IHubContext<MaintenanceHub, IMaintenanceClient>
{
    public TestHubClients TestClients { get; } = new();
    public IHubClients<IMaintenanceClient> Clients => TestClients;
    public IGroupManager Groups => null!;
}

public class CacheAndRealTimeTicketingTests
{
    private AppDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: Guid.NewGuid().ToString())
            .Options;
        return new AppDbContext(options);
    }

    private ICacheService CreateCacheService()
    {
        var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var distributedCache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        return new CacheService(distributedCache, memoryCache, NullLogger<CacheService>.Instance);
    }

    [Fact]
    public async Task CacheService_StoresAndRetrievesValues()
    {
        var cache = CreateCacheService();
        var testItem = new { Name = "Test PLC", Model = "S7-1500" };

        await cache.SetAsync("test:plc:1", testItem, TimeSpan.FromMinutes(5));
        var retrieved = await cache.GetAsync<dynamic>("test:plc:1");

        Assert.NotNull(retrieved);
    }

    [Fact]
    public async Task CacheService_GetOrSetAsync_ExecutesFactoryOnlyOnce()
    {
        var cache = CreateCacheService();
        int factoryCalls = 0;

        Task<string> Factory()
        {
            factoryCalls++;
            return Task.FromResult("Cached Result");
        }

        var res1 = await cache.GetOrSetAsync("test:key", Factory);
        var res2 = await cache.GetOrSetAsync("test:key", Factory);

        Assert.Equal("Cached Result", res1);
        Assert.Equal("Cached Result", res2);
        Assert.Equal(1, factoryCalls);
    }

    [Fact]
    public async Task MaintenanceTicketController_CreateTicket_InvalidatesCacheAndBroadcastsSignalR()
    {
        using var context = CreateContext();
        var ticketRepo = new MaintenanceTicketRepository(context);
        var cache = CreateCacheService();
        var hubContext = new TestHubContext();

        var controller = new MaintenanceTicketController(ticketRepo, hubContext, cache);

        // Pre-populate the ticket list and dashboard caches (unauthenticated test request: "all" scope).
        var listKey = await cache.TenantKeyAsync(null, CacheKeyFactory.Tickets.Namespace, CacheKeyFactory.Tickets.List());
        var dashboardKey = await cache.TenantKeyAsync(null, CacheKeyFactory.Dashboard.Namespace, CacheKeyFactory.Dashboard.Metrics);
        await cache.SetAsync(listKey, new List<MaintenanceTicket>(), TimeSpan.FromMinutes(10));
        await cache.SetAsync(dashboardKey, new { Total = 0 }, TimeSpan.FromMinutes(10));

        var newTicket = new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            Title = "Thermal Overheat on Spindle",
            Status = "Open",
            Priority = "High",
            CreatedAt = DateTime.UtcNow
        };

        // Act
        var result = await controller.CreateTicket(TestSupport.Body<CreateTicketRequest>(newTicket));

        // Assert
        var createdResult = Assert.IsType<CreatedAtActionResult>(result.Result);
        var created = Assert.IsType<MaintenanceTicket>(createdResult.Value);
        Assert.Equal("Thermal Overheat on Spindle", created.Title);

        // Verify SignalR broadcast was sent
        Assert.Single(hubContext.TestClients.TestClient.CreatedTickets);
        Assert.Equal(created.Id, hubContext.TestClients.TestClient.CreatedTickets[0].Id);

        // Verify dashboard metrics and list caches were invalidated: the namespaces moved to a new
        // generation, so the keys now resolve elsewhere and the old entries are unreachable.
        Assert.NotEqual(listKey, await cache.TenantKeyAsync(null, CacheKeyFactory.Tickets.Namespace, CacheKeyFactory.Tickets.List()));
        Assert.Null(await cache.GetAsync<List<MaintenanceTicket>>(await cache.TenantKeyAsync(null, CacheKeyFactory.Tickets.Namespace, CacheKeyFactory.Tickets.List())));
        Assert.Null(await cache.GetAsync<object>(await cache.TenantKeyAsync(null, CacheKeyFactory.Dashboard.Namespace, CacheKeyFactory.Dashboard.Metrics)));
    }

    [Fact]
    public async Task MaintenanceTicketController_UpdateStatus_InvalidatesAndBroadcasts()
    {
        using var context = CreateContext();
        var ticketRepo = new MaintenanceTicketRepository(context);
        var cache = CreateCacheService();
        var hubContext = new TestHubContext();

        var initialTicket = new MaintenanceTicket
        {
            Id = Guid.NewGuid(),
            Title = "Hydraulic Pressure Alarm",
            Status = "Open",
            Priority = "Critical",
            CreatedAt = DateTime.UtcNow
        };
        await ticketRepo.CreateAsync(initialTicket);

        var controller = new MaintenanceTicketController(ticketRepo, hubContext, cache);

        // Act
        var result = await controller.UpdateStatus(initialTicket.Id, "inprogress");

        // Assert
        Assert.IsType<NoContentResult>(result);
        Assert.Single(hubContext.TestClients.TestClient.StatusChanges);
        // The canonical spelling is stored and announced, whatever case the caller used.
        Assert.Equal("InProgress", hubContext.TestClients.TestClient.StatusChanges[0].Status);
        Assert.Single(hubContext.TestClients.TestClient.UpdatedTickets);
        Assert.Equal("InProgress", hubContext.TestClients.TestClient.UpdatedTickets[0].Status);
    }

    [Fact]
    public async Task TicketList_IsCachedPerTenant_AndInvalidatedForEveryTenant()
    {
        var cache = CreateCacheService();
        var repo = new FakeMaintenanceTicketRepository();
        repo.Tickets.Add(new MaintenanceTicket { Id = Guid.NewGuid(), Title = "A", Status = "Open", OrganizationId = "org-a" });

        MaintenanceTicketController ControllerFor(string scope)
        {
            var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
            http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = scope;
            return new MaintenanceTicketController(repo, new TestHubContext(), cache)
            {
                ControllerContext = new ControllerContext { HttpContext = http }
            };
        }

        var orgA = Assert.IsAssignableFrom<IEnumerable<MaintenanceTicket>>(Assert.IsType<OkObjectResult>((await ControllerFor("org-a").GetTickets(null)).Result).Value);
        Assert.Single(orgA);

        // Another tenant must not be served org-a's cached list.
        repo.Tickets.Clear();
        var orgB = Assert.IsAssignableFrom<IEnumerable<MaintenanceTicket>>(Assert.IsType<OkObjectResult>((await ControllerFor("org-b").GetTickets(null)).Result).Value);
        Assert.Empty(orgB);

        // org-a still hits its own entry until a write invalidates the namespace for everyone.
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<MaintenanceTicket>>(Assert.IsType<OkObjectResult>((await ControllerFor("org-a").GetTickets(null)).Result).Value));
        await ControllerFor("org-b").CreateTicket(new CreateTicketRequest { Title = "B", Status = "Open" });
        repo.Tickets.Clear();
        Assert.Empty(Assert.IsAssignableFrom<IEnumerable<MaintenanceTicket>>(Assert.IsType<OkObjectResult>((await ControllerFor("org-a").GetTickets(null)).Result).Value));
    }

    [Fact]
    public async Task TicketList_NarrowsToAStation_WithinTheCallersTenant()
    {
        // Follow-up tickets-station-filter: a station kiosk asks for its station's tickets instead of the tenant's whole
        // list; the tenant filter applies first, so a station id never reaches another organisation's tickets.
        var stationA = Guid.NewGuid();
        var stationB = Guid.NewGuid();
        await using var context = CreateContext();
        context.MaintenanceTickets.AddRange(
            new MaintenanceTicket { Id = Guid.NewGuid(), Title = "A open", Status = "Open", OrganizationId = "org-a", MachineId = stationA },
            new MaintenanceTicket { Id = Guid.NewGuid(), Title = "A closed", Status = "Closed", OrganizationId = "org-a", MachineId = stationA },
            new MaintenanceTicket { Id = Guid.NewGuid(), Title = "B open", Status = "Open", OrganizationId = "org-a", MachineId = stationB },
            new MaintenanceTicket { Id = Guid.NewGuid(), Title = "No station", Status = "Open", OrganizationId = "org-a" },
            new MaintenanceTicket { Id = Guid.NewGuid(), Title = "Other tenant", Status = "Open", OrganizationId = "org-b", MachineId = stationA });
        await context.SaveChangesAsync();
        context.CurrentOrganizationId = "org-a";
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = "org-a";
        var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(context), new TestHubContext(), CreateCacheService())
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        static string[] Titles(ActionResult<IEnumerable<MaintenanceTicket>> answer) =>
            Assert.IsAssignableFrom<IEnumerable<MaintenanceTicket>>(Assert.IsType<OkObjectResult>(answer.Result).Value).Select(t => t.Title).OrderBy(t => t).ToArray();

        Assert.Equal(new[] { "A closed", "A open", "B open", "No station" }, Titles(await controller.GetTickets(null)));
        Assert.Equal(new[] { "A closed", "A open" }, Titles(await controller.GetTickets(null, new TicketListQuery { StationId = stationA })));
        Assert.Equal(new[] { "A open" }, Titles(await controller.GetTickets("Open", new TicketListQuery { StationId = stationA })));
        // The cached tenant list is not narrowed for the next caller.
        Assert.Equal(4, Titles(await controller.GetTickets(null)).Length);

        // Paged, in the database.
        var page = Assert.IsType<TicketPageDto>(Assert.IsType<OkObjectResult>(
            (await controller.GetTickets(null, new TicketListQuery { Limit = 50, StationId = stationA }, new Heimdall.Backend.Api.Services.Tickets.TicketListService(context))).Result).Value);
        Assert.Equal(new[] { "A closed", "A open" }, page.Items.Select(t => t.Title).OrderBy(t => t).ToArray());
        Assert.Equal(2, page.Total);
    }

    [Fact]
    public async Task NamespaceGeneration_IsSharedThroughTheDistributedCache()
    {
        // Two backend instances: separate L1 memory, one L2 (Redis stand-in).
        var distributed = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var instanceA = new CacheService(distributed, new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var instanceB = new CacheService(distributed, new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);

        var keyA = await instanceA.NamespacedKeyAsync("tickets", "list:all");
        Assert.Equal(keyA, await instanceB.NamespacedKeyAsync("tickets", "list:all"));

        await instanceA.InvalidateNamespaceAsync("tickets");
        Assert.NotEqual(keyA, await instanceA.NamespacedKeyAsync("tickets", "list:all"));
    }

    [Fact]
    public async Task SetAsync_WithAnUnchangedPayload_WritesTheDistributedCacheAgain()
    {
        // Redis may have lost the key (expiry, eviction, restart): an identical second write must reach it.
        var distributed = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var cache = new CacheService(distributed, new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var payload = new { Name = "Test PLC" };

        await cache.SetAsync("test:rewrite", payload);
        await distributed.RemoveAsync("test:rewrite");
        await cache.SetAsync("test:rewrite", payload);

        Assert.NotNull(await distributed.GetStringAsync("test:rewrite"));
    }
}
