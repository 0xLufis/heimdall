using System.Text.Json;
using App.Agent.Daemon;
using App.Agent.Daemon.Extensions;
using App.Agent.Daemon.Reporting;
using App.Backend.Api.Services;
using App.Contracts.Extensions;
using App.Infrastructure.Repositories;
using App.Shared.Entities;
using App.Shared.Protos;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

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
            Hostname = "ipc-hierarchy", MachineIdentifier = MachineId, MacAddress = "02:00:00:00:20:01",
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
            ComponentName = "Pressure-Sensor-01", ComponentType = "sensor", Technology = "Modbus-RTU",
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
}
