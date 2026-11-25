using System.Text.Json;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Reporting;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Extensions;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Components an agent reports through the extension API, with their parent hints, reach the backend's inventory
/// (review findings backend-01, backend-05): a component without a parent id, or with an unreadable payload, never
/// fails the whole report.
/// </summary>
public class ReportedComponentHierarchyTests
{
    private const string MachineId = "HMD-HIERARCHY";

    /// <summary>The component the agent's <see cref="ExtensionComponentContributor"/> builds for a submission.</summary>
    private static InventoryComponent Extension(CustomComponentSubmission submission)
    {
        var registry = new ExtensionRegistry(new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()), NullLogger<ExtensionRegistry>.Instance);
        Assert.True(registry.RegisterOrUpdateComponent(submission, out var error), error);
        return new ExtensionComponentContributor(registry).CreateComponents(new SystemInfoData()).Single();
    }

    private static SystemInfoRequest Report(params InventoryComponent[] components)
    {
        var request = new SystemInfoRequest
        {
            Hostname = "ipc-hierarchy",
            MachineIdentifier = MachineId,
            MacAddress = "02:00:00:00:20:01",
            LastOnline = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
        };
        request.Components.AddRange(components);
        return request;
    }

    private static async Task<SystemInfoResponse> IngestAsync(TestDbContextFactory factory, SystemInfoRequest request)
    {
        await using var db = factory.CreateDbContext();
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
            new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build());
        return await ingestion.ProcessSystemInfoAsync(request);
    }

    private static async Task<Dictionary<string, PcHardware>> ItemsAsync(TestDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.InventoryItems.AsNoTracking().OfType<PcHardware>().ToDictionaryAsync(i => i.Name);
    }

    [Fact]
    public async Task ExtensionComponent_WithoutAParentId_IsStored()
    {
        var factory = TestSupport.NewFactory("extension-null-parent");
        var sensor = Extension(new CustomComponentSubmission
        {
            ComponentName = "Pressure-Sensor-01",
            ComponentType = "sensor",
            Technology = "Modbus-RTU",
            Data = new Dictionary<string, object> { ["bar"] = 4.2 }
        });
        // What every extension component carries when no parent id is set.
        Assert.Contains("\"ParentComponentId\":null", sensor.DataJson);

        var response = await IngestAsync(factory, Report(sensor));

        Assert.True(response.Success, response.Message);
        var stored = (await ItemsAsync(factory))["Pressure-Sensor-01"];
        Assert.Null(stored.ParentId);
        Assert.Equal(4.2, stored.Metadata!.RootElement.GetProperty("Data").GetProperty("bar").GetDouble());
    }

    [Fact]
    public async Task UnreadableComponentPayloads_AreLeftOut_NotTheWholeReport()
    {
        var factory = TestSupport.NewFactory("extension-unreadable");
        var report = Report(
            // The OS block is not JSON (it used to fail the report in the fallback that stored it alone).
            new InventoryComponent { Name = "Software", Type = "software", Technology = "Agent", DataJson = "{ not json" },
            new InventoryComponent { Name = "Gauge-A", Type = "sensor", Technology = "Custom", DataJson = """{"ParentComponentId":42,"Data":{"v":1}}""" },
            new InventoryComponent { Name = "Gauge-B", Type = "sensor", Technology = "Custom", DataJson = """{"ParentComponentId":"not-a-guid","ParentComponentName":7,"Data":{"v":2}}""" },
            new InventoryComponent { Name = "IndustrialOT", Type = "ot_runtime", Technology = "Agent", DataJson = """{"AdsState":5,"OpcConnected":"yes","PlcDrivers":{}}""" });

        var response = await IngestAsync(factory, report);

        Assert.True(response.Success, response.Message);
        var items = await ItemsAsync(factory);
        Assert.Null(items["Software"].Metadata);
        Assert.Null(items["Gauge-A"].ParentId);
        Assert.Null(items["Gauge-B"].ParentId);
        await using var db = factory.CreateDbContext();
        var pc = await db.ClientPcs.AsNoTracking().SingleAsync();
        Assert.NotNull(pc.LastOnline);
    }

    private static InventoryComponent Sensor(string name, string? parentName = null, Guid? parentId = null) => Extension(new CustomComponentSubmission
    {
        ComponentName = name,
        ComponentType = "sensor",
        Technology = "IO-Link",
        ParentComponentName = parentName,
        ParentComponentId = parentId,
        Data = new Dictionary<string, object> { ["rpm"] = 1750 }
    });

    private static SystemInfoRequest Declared(string[] completeFamilies, params InventoryComponent[] components)
    {
        var request = Report(components);
        request.Coverage = new ReportCoverage();
        request.Coverage.CompleteFamilies.AddRange(completeFamilies);
        return request;
    }

    /// <summary>A new child of a parent stored by an earlier report (the extension API use case).</summary>
    private static async Task ChildOfAStoredParentScenario(TestDbContextFactory factory)
    {
        Assert.True((await IngestAsync(factory, Report(Sensor("Drive-Inverter-Master")))).Success);
        var master = (await ItemsAsync(factory))["Drive-Inverter-Master"];

        var response = await IngestAsync(factory, Report(Sensor("Drive-Inverter-Master"), Sensor("Opto-Encoder-01", parentName: "Drive-Inverter-Master")));
        Assert.True(response.Success, response.Message);
        var items = await ItemsAsync(factory);
        Assert.Equal(master.Id, items["Drive-Inverter-Master"].Id);
        Assert.Equal(master.Id, items["Opto-Encoder-01"].ParentId);

        // The next report (unchanged) is still accepted: the device is not stuck.
        Assert.True((await IngestAsync(factory, Report(Sensor("Drive-Inverter-Master"), Sensor("Opto-Encoder-01", parentName: "Drive-Inverter-Master")))).Success);
        // A parent that is not in this report but stored for the client PC is found as well.
        Assert.True((await IngestAsync(factory, Report(Sensor("Encoder-02", parentName: "drive-inverter-master")))).Success);
        Assert.Equal(master.Id, (await ItemsAsync(factory))["Encoder-02"].ParentId);
    }

    [Fact]
    public Task NewChildOfAStoredParent_IsLinkedToTheStoredRow() =>
        ChildOfAStoredParentScenario(TestSupport.NewFactory("hierarchy-stored-parent"));

    [PostgresFact]
    public async Task NewChildOfAStoredParent_IsLinkedToTheStoredRow_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_hierarchy");
        await using var dataSource = database.BackendDataSource();
        await ChildOfAStoredParentScenario(new TestDbContextFactory(
            new DbContextOptionsBuilder<Heimdall.Shared.Data.AppDbContext>().UseNpgsql(dataSource).UseSnakeCaseNamingConvention().Options));
    }

    [Fact]
    public async Task AgentSuppliedParentId_LinksOnlyToAnItemOfTheSameClientPc()
    {
        var factory = TestSupport.NewFactory("hierarchy-parent-id");
        var foreignItem = new PcHardware { Id = Guid.NewGuid(), Name = "Other-Tenant-Drive", OrganizationId = "org-b" };
        await using (var db = factory.CreateDbContext())
        {
            db.ClientPcs.Add(new ClientPc
            {
                Id = Guid.NewGuid(),
                Name = "PC-B",
                MacAddress = "02:00:00:00:20:0B",
                MachineIdentifier = "HMD-B",
                OrganizationId = "org-b",
                InventoryItems = new List<BaseInventoryItem> { foreignItem }
            });
            await db.SaveChangesAsync();
        }

        Assert.True((await IngestAsync(factory, Report(Sensor("Gateway-01"), Sensor("Probe-01", parentId: foreignItem.Id)))).Success);
        var items = await ItemsAsync(factory);
        Assert.Null(items["Probe-01"].ParentId);

        // The id of one of its own stored items is taken.
        var gateway = items["Gateway-01"];
        Assert.True((await IngestAsync(factory, Report(Sensor("Gateway-01"), Sensor("Probe-01", parentId: gateway.Id)))).Success);
        Assert.Equal(gateway.Id, (await ItemsAsync(factory))["Probe-01"].ParentId);
    }

    [Fact]
    public async Task ParentsWithinOneReport_OfANewDevice_AreLinked_WithoutCycles()
    {
        var factory = TestSupport.NewFactory("hierarchy-new-device");
        var response = await IngestAsync(factory, Report(
            Sensor("Cabinet"), Sensor("Drive", parentName: "Cabinet"), Sensor("Encoder", parentName: "Drive"),
            Sensor("Loop-A", parentName: "Loop-B"), Sensor("Loop-B", parentName: "Loop-A")));

        Assert.True(response.Success, response.Message);
        var items = await ItemsAsync(factory);
        Assert.Equal(items["Cabinet"].Id, items["Drive"].ParentId);
        Assert.Equal(items["Drive"].Id, items["Encoder"].ParentId);
        // Two components naming each other: one link is made, the other would close a cycle.
        Assert.False(items["Loop-A"].ParentId == items["Loop-B"].Id && items["Loop-B"].ParentId == items["Loop-A"].Id);
    }

    [Fact]
    public async Task RemovedParent_LeavesItsReportedChildInPlace()
    {
        var factory = TestSupport.NewFactory("hierarchy-removed-parent");
        Assert.True((await IngestAsync(factory, Declared(new[] { "Extensions" }, Sensor("Drive"), Sensor("Encoder", parentName: "Drive")))).Success);
        var encoder = (await ItemsAsync(factory))["Encoder"];

        // The parent was unregistered; the child still reports (the extension family is complete).
        Assert.True((await IngestAsync(factory, Declared(new[] { "Extensions" }, Sensor("Encoder", parentName: "Drive")))).Success);

        var items = await ItemsAsync(factory);
        Assert.False(items.ContainsKey("Drive"));
        Assert.Equal(encoder.Id, items["Encoder"].Id);
        Assert.Null(items["Encoder"].ParentId);
    }
}
