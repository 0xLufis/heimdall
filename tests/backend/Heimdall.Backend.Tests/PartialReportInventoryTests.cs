using System.Text.Json;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Reporting;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Drivers;
using Heimdall.Contracts.Inventory;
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
/// Partial system-info reports (review findings main-25, backend-17): a heartbeat without the hardware and software
/// slices, a report trimmed for size, one whose contributor failed and a diagnostic snapshot without the industrial-OT
/// component must not wipe the stored inventory. The agent declares the component families a report carries in full
/// (<c>SystemInfoRequest.coverage</c>); the backend removes only items of those families, and a report from an older
/// agent (no declaration) removes nothing and never replaces stored values with blank ones.
/// </summary>
public class PartialReportInventoryTests
{
    private const string MachineId = "HMD-PARTIAL";
    private const string Mac = "02:00:00:00:10:01";

    // ---- agent side -------------------------------------------------------------------------------------------

    private static SystemInfoData Snapshot() => new()
    {
        Hostname = "IPC-07",
        MachineIdentifier = "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        MacAddress = "02:91:48:86:5B:7B",
        LastOnline = DateTimeOffset.UtcNow,
        Hardware = new HardwareInfo
        {
            Cpu = "Intel Core i7",
            Ram = "16 GB",
            Motherboard = "ASUS",
            Drivers = new List<DeviceDriver> { new() { DeviceName = "Fieldbus Interface Card", DriverVersion = "2.1.0" } }
        },
        Software = new SoftwareInfo { OsVersion = "Windows 11 IoT", InstalledPackages = new() { "TwinCAT 3.1" }, IPAddress = "10.0.0.5" },
        Disk = new DiskData { TotalFreeGB = 120, OsDriveFreeGB = 80, PhysicalDrives = new() { new() { Model = "SSD", SizeBytes = 512_000_000_000 } } },
        IndustrialOt = new IndustrialOtData { AdsState = "DISABLED", PlcDrivers = new() { new() { Name = "line1", Kind = "OpcUa" } } },
        LiveTelemetry = new LiveTelemetryData { CpuLoad = "12.5%", CpuUsagePercent = 12.5, RamUsage = "40.0%", RamUsagePercent = 40, Timestamp = DateTimeOffset.UtcNow }
    };

    private static SystemInfoReporter Reporter(RecordingMqtt mqtt, params IComponentContributor[] extra) =>
        new(NullLogger<SystemInfoReporter>.Instance,
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig { MaxReportPayloadBytes = 16_384 }),
            mqtt, new IComponentContributor[] { new IndustrialOtComponentContributor() }.Concat(extra));

    [Fact]
    public async Task Reporter_DeclaresOnlyTheFamiliesAReportCarriesInFull()
    {
        var mqtt = new RecordingMqtt();
        var reporter = Reporter(mqtt);

        // Full snapshot: every collected family is complete.
        await reporter.ReportInfoAsync(Snapshot());
        var full = mqtt.Last();
        Assert.Equal(new[] { "Drivers", "Hardware", "IndustrialOT", "PhysicalDrives", "Software" }, full.Coverage.CompleteFamilies);

        // Heartbeat (the Worker leaves the uncollected slices null): no hardware, software or driver component, and
        // those families are not declared, so the backend keeps what it has.
        var heartbeat = Snapshot();
        heartbeat.Hardware = null;
        heartbeat.Software = null;
        await reporter.ReportInfoAsync(heartbeat);
        var partial = mqtt.Last();
        Assert.DoesNotContain(partial.Components, c => c.Name is "Hardware" or "Software" or "Drivers");
        Assert.Equal(new[] { "IndustrialOT", "PhysicalDrives" }, partial.Coverage.CompleteFamilies);

        // A heartbeat an older agent version spooled (empty slices) and a diagnostic snapshot (no industrial-OT slice)
        // send no blank components and declare none of those families.
        var spooled = Snapshot();
        spooled.Hardware = new HardwareInfo();
        spooled.Software = new SoftwareInfo();
        spooled.IndustrialOt = null;
        await reporter.ReportInfoAsync(spooled);
        var replayed = mqtt.Last();
        Assert.DoesNotContain(replayed.Components, c => c.Name is "Hardware" or "Software" or "Drivers" or "IndustrialOT");
        Assert.Equal(new[] { "PhysicalDrives" }, replayed.Coverage.CompleteFamilies);
    }

    [Fact]
    public async Task Reporter_DoesNotDeclareAFamilyWhoseContributorFailed_OrWhoseComponentWasTrimmed()
    {
        var mqtt = new RecordingMqtt();
        var reporter = Reporter(mqtt, new ThrowingExtensionContributor());

        var report = Snapshot();
        // Larger than the 16 KiB limit on its own: the software component is left out for size.
        report.Software!.InstalledPackages = Enumerable.Range(0, 2_000).Select(i => $"Package number {i:D5}").ToList();
        await reporter.ReportInfoAsync(report);

        var published = mqtt.Last();
        Assert.DoesNotContain(published.Components, c => c.Name == "Software");
        Assert.DoesNotContain("Software", published.Coverage.CompleteFamilies);
        Assert.DoesNotContain(ReportedInventoryFamilies.Extensions, published.Coverage.CompleteFamilies);
        Assert.Contains("Hardware", published.Coverage.CompleteFamilies);
    }

    [Fact]
    public void Families_ClassifyComponentsByName_AndBlankDataCarriesNoValue()
    {
        Assert.Equal("Drivers", ReportedInventoryFamilies.Of("Drivers"));
        Assert.Equal(ReportedInventoryFamilies.Plugins, ReportedInventoryFamilies.Of("plugin:kiosk-browser"));
        Assert.Equal(ReportedInventoryFamilies.Extensions, ReportedInventoryFamilies.Of("Opto-Encoder-01"));
        Assert.Null(ReportedInventoryFamilies.Of("Live Telemetry"));
        Assert.Null(ReportedInventoryFamilies.Of("Events"));

        static bool Blank(string json) => ReportedInventoryFamilies.IsBlank(JsonDocument.Parse(json).RootElement);
        Assert.True(Blank(JsonSerializer.Serialize(new HardwareInfo())));
        Assert.True(Blank(JsonSerializer.Serialize(new SoftwareInfo())));
        Assert.True(Blank("""{"a":{"b":[]},"c":null,"d":"  "}"""));
        Assert.False(Blank("""{"Cpu":"","Cores":0}"""));
        Assert.False(Blank("""{"Connected":false}"""));
        Assert.False(Blank("""{"Cpu":"i7"}"""));
    }

    // ---- backend side -----------------------------------------------------------------------------------------

    private static InventoryComponent Component(string name, string type, object data) =>
        new() { Name = name, Technology = "Agent", Type = type, DataJson = JsonSerializer.Serialize(data) };

    private static InventoryComponent Hardware() => Component("Hardware", "hardware",
        new { Cpu = "Intel Core i7", Ram = "16 GB", Motherboard = "ASUS", NetworkAdapters = new[] { "eth0" }, Drivers = new[] { new { DeviceName = "NIC" } } });
    private static InventoryComponent Software() => Component("Software", "software",
        new { OsVersion = "Windows 11 IoT", InstalledPackages = new[] { "TwinCAT 3.1" }, Domain = "PLANT", IPAddress = "10.0.0.5" });
    private static InventoryComponent Drivers() => Component("Drivers", "driver", new[] { new { DeviceName = "NIC", DriverVersion = "1.0" } });
    private static InventoryComponent IndustrialOt(long reads) => Component("IndustrialOT", "ot_runtime",
        new { AdsAmsNetId = "", AdsState = "DISABLED", OpcEndpoint = "opc.tcp://plc:4840", OpcConnected = true, PlcDrivers = new[] { new { Name = "line1", ReadCount = reads } } });
    private static InventoryComponent Plugin(string id) =>
        new() { Name = "plugin:" + id, Technology = "HeimdallPlugin", Type = "Plugin", DataJson = JsonSerializer.Serialize(new { pluginId = id, state = "Running" }) };
    private static InventoryComponent Extension(string name) =>
        new() { Name = name, Technology = "Sensor", Type = "encoder", DataJson = JsonSerializer.Serialize(new { Data = new { Rpm = 1200 }, IsSigned = true }) };

    // What an older agent's heartbeat sends for the slices it did not collect.
    private static InventoryComponent BlankHardware() => Component("Hardware", "hardware", new HardwareInfo());
    private static InventoryComponent BlankSoftware() => Component("Software", "software", new SoftwareInfo());

    private static SystemInfoRequest Report(string[]? completeFamilies, params InventoryComponent[] components)
    {
        var request = new SystemInfoRequest
        {
            Hostname = "ipc-partial",
            MachineIdentifier = MachineId,
            MacAddress = Mac,
            LastOnline = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
            DiskInfo = new DiskInfo { TotalFreeGb = 100, OsDriveFreeGb = 50 }
        };
        request.Components.AddRange(components);
        if (completeFamilies != null)
        {
            request.Coverage = new ReportCoverage();
            request.Coverage.CompleteFamilies.AddRange(completeFamilies);
        }
        return request;
    }

    private static async Task IngestAsync(TestDbContextFactory factory, SystemInfoRequest request)
    {
        await using var db = factory.CreateDbContext();
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
            new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build());
        Assert.True((await ingestion.ProcessSystemInfoAsync(request)).Success);
    }

    private static async Task<(ClientPc Pc, Dictionary<string, PcHardware> Items)> StoredAsync(TestDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        var pc = await db.ClientPcs.AsNoTracking().SingleAsync();
        var items = await db.InventoryItems.AsNoTracking().OfType<PcHardware>().ToDictionaryAsync(i => i.Name);
        return (pc, items);
    }

    private static string? Text(JsonDocument? document, string property) =>
        document != null && document.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [Fact]
    public async Task OlderAgentsHeartbeat_KeepsTheStoredInventoryAndOsMetadata_AndUpdatesTheIndustrialOtKeys()
    {
        var factory = TestSupport.NewFactory("legacy-heartbeat");
        await IngestAsync(factory, Report(null, Hardware(), Software(), Drivers(), IndustrialOt(reads: 1)));
        var (_, before) = await StoredAsync(factory);

        // Heartbeat of an agent without the declaration: blank hardware and software, no drivers component.
        await IngestAsync(factory, Report(null, BlankHardware(), BlankSoftware(), IndustrialOt(reads: 2)));

        var (pc, items) = await StoredAsync(factory);
        Assert.Equal(before["Drivers"].Id, items["Drivers"].Id);
        Assert.Equal("Intel Core i7", Text(items["Hardware"].Metadata, "Cpu"));
        Assert.Equal("Windows 11 IoT", Text(items["Software"].Metadata, "OsVersion"));
        Assert.Equal("Windows 11 IoT", Text(pc.SystemMetadata, "OsVersion"));
        Assert.Equal("10.0.0.5", pc.IpAddress);
        Assert.Equal(2, pc.SystemMetadata!.RootElement.GetProperty("PlcDrivers")[0].GetProperty("ReadCount").GetInt64());
    }

    [Fact]
    public async Task OlderAgentsReportWithoutIndustrialOt_KeepsTheIndustrialOtItemAndKeys()
    {
        var factory = TestSupport.NewFactory("legacy-snapshot");
        await IngestAsync(factory, Report(null, Hardware(), Software(), Drivers(), IndustrialOt(reads: 1)));

        // A diagnostic snapshot: an OS block but no industrial-OT component.
        await IngestAsync(factory, Report(null, Hardware(), Software(), Drivers()));

        var (pc, items) = await StoredAsync(factory);
        Assert.True(items.ContainsKey("IndustrialOT"));
        Assert.Equal("opc.tcp://plc:4840", Text(pc.SystemMetadata, "OpcEndpoint"));
        Assert.Equal("Windows 11 IoT", Text(pc.SystemMetadata, "OsVersion"));
    }

    [Fact]
    public async Task DeclaredReports_RemoveOnlyItemsOfCompleteFamilies()
    {
        var factory = TestSupport.NewFactory("declared-report");
        await IngestAsync(factory, Report(new[] { "Drivers", "Extensions", "Hardware", "IndustrialOT", "Plugins", "Software" },
            Hardware(), Software(), Drivers(), IndustrialOt(reads: 1), Plugin("a"), Plugin("b"), Extension("Opto-Encoder-01")));
        var (_, before) = await StoredAsync(factory);
        Assert.Equal(7, before.Count);

        // Heartbeat: no hardware / software slice; the plugins and the industrial-OT slice are complete and unchanged.
        await IngestAsync(factory, Report(new[] { "Extensions", "IndustrialOT", "Plugins" },
            IndustrialOt(reads: 1), Plugin("a"), Plugin("b"), Extension("Opto-Encoder-01")));
        var (pc, items) = await StoredAsync(factory);
        Assert.Equal(before.Keys.OrderBy(k => k), items.Keys.OrderBy(k => k));
        Assert.All(before, b => Assert.Equal(b.Value.Id, items[b.Key].Id));
        Assert.Equal("Windows 11 IoT", Text(pc.SystemMetadata, "OsVersion"));

        // Plugin b was removed and the PLC connections are gone (complete families, not named); the extension
        // component was left out for size (its family is not declared), so it stays.
        await IngestAsync(factory, Report(new[] { "IndustrialOT", "Plugins" }, Plugin("a")));
        (pc, items) = await StoredAsync(factory);
        Assert.Equal(new[] { "Drivers", "Hardware", "Opto-Encoder-01", "Software", "plugin:a" }, items.Keys.OrderBy(k => k, StringComparer.Ordinal));
        Assert.Null(Text(pc.SystemMetadata, "OpcEndpoint"));
        Assert.False(pc.SystemMetadata!.RootElement.TryGetProperty("PlcDrivers", out _));
        Assert.Equal("Windows 11 IoT", Text(pc.SystemMetadata, "OsVersion"));
    }

    [Fact]
    public async Task DeclaredReport_WithABlankComponent_DoesNotTreatItsFamilyAsComplete()
    {
        var factory = TestSupport.NewFactory("declared-blank");
        await IngestAsync(factory, Report(new[] { "Hardware", "Software" }, Hardware(), Software()));

        // Declared complete but carrying only empty values: the stored values stay.
        await IngestAsync(factory, Report(new[] { "Hardware", "Software" }, BlankHardware(), BlankSoftware()));

        var (pc, items) = await StoredAsync(factory);
        Assert.Equal("Intel Core i7", Text(items["Hardware"].Metadata, "Cpu"));
        Assert.Equal("Windows 11 IoT", Text(pc.SystemMetadata, "OsVersion"));
    }

    private sealed class ThrowingExtensionContributor : IComponentContributor
    {
        public InventoryComponent? CreateComponent(SystemInfoData data) => throw new InvalidOperationException("extension bug");
    }

    private sealed class RecordingMqtt : Heimdall.Agent.Daemon.Interfaces.IMqttAgentClient
    {
        private readonly List<byte[]> _payloads = new();
        public SystemInfoRequest Last() => SystemInfoRequest.Parser.ParseFrom(_payloads[^1]);
        public bool IsConnected => true;
        public string BrokerHost => "test";
        public int BrokerPort => 1883;
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : Google.Protobuf.IMessage
        {
            _payloads.Add(Google.Protobuf.MessageExtensions.ToByteArray(message));
            return Task.FromResult(true);
        }
        public Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
        {
            _payloads.Add(payload);
            return Task.FromResult(true);
        }
        public Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
