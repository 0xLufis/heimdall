using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Backend.Api.Services.Telemetry;
using Heimdall.Contracts.Mqtt;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Payload identity vs topic identity and bounded auto-registration (2026-11 security review, round 2): the
/// machine identifier a payload claims must be the device of the topic it was published on, and unknown
/// devices create organisation-less client PCs only within a rate and a total limit.
/// </summary>
public class PayloadTopicIdentityTests
{
    [Theory]
    [InlineData("HW-A", null, "HW-A")]
    [InlineData("HW-A", "", "HW-A")]
    [InlineData("HW-A", " HW-A ", "HW-A")]
    [InlineData("A_B", "A/B", "A/B")]
    public void PayloadIdentity_MatchingOrEmpty_IsAccepted(string topicId, string? payloadId, string expected)
        => Assert.Equal(expected, MqttIngestionHostedService.BindPayloadIdentity(topicId, payloadId, "telemetry"));

    [Fact]
    public void PayloadIdentity_OfAnotherDevice_IsRefused()
        => Assert.Throws<MqttIngestionHostedService.PayloadIdentityMismatchException>(
            () => MqttIngestionHostedService.BindPayloadIdentity("HW-A", "HW-B", "events"));

    private static (MqttIngestionHostedService Service, ServiceProvider Provider, TestDbContextFactory Factory) Host(string prefix)
    {
        var factory = TestSupport.NewFactory(prefix);
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        services.AddScoped(_ => factory.CreateDbContext());
        services.AddScoped<IControllerRepository>(sp => new ControllerRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ITelemetryIngestionService>(sp => new TelemetryIngestionService(
            NullLogger<TelemetryIngestionService>.Instance, sp.GetRequiredService<IControllerRepository>(), factory,
            new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build()));
        var provider = services.BuildServiceProvider();
        var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance, Options.Create(new MqttOptions { EmbeddedBrokerEnabled = false }),
            new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Test" });
        var service = new MqttIngestionHostedService(NullLogger<MqttIngestionHostedService>.Instance, broker,
            provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new MqttOptions()), new ConfigurationBuilder().Build());
        return (service, provider, factory);
    }

    private static MqttIngestionItem Item(string topicId, string channel, IMessage message) =>
        new(topicId, $"heimdall/devices/{topicId}/{channel}", channel, message.ToByteArray(), null, DateTimeOffset.UtcNow);

    [Fact]
    public async Task Messages_ClaimingAnotherDevice_AreQuarantined_NotIngested()
    {
        var (service, provider, factory) = Host("payload-identity");
        await using var _ = provider;
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "B", Hostname = "ipc-b", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "HW-B", OrganizationId = "org-b" });
            await seed.SaveChangesAsync();
        }

        await service.ProcessItemAsync(Item("HW-A", MqttTopics.SystemInfoChannel, new SystemInfoRequest
        {
            Hostname = "ipc-b",
            MachineIdentifier = "HW-B",
            MacAddress = "02:00:00:00:00:0C",
            LastOnline = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
        }), CancellationToken.None);
        await service.ProcessItemAsync(Item("HW-A", MqttTopics.EventsChannel, new AgentEventMessage
        {
            MachineIdentifier = "HW-B",
            Source = "Test",
            Level = "Error",
            Message = "forged"
        }), CancellationToken.None);

        await using var check = factory.CreateDbContext();
        Assert.Equal(1, await check.ClientPcs.CountAsync());
        Assert.Empty(await check.AgentEvents.ToListAsync());
        var quarantined = await check.MalformedTelemetryRecords.OrderBy(r => r.IngestionChannel).ToListAsync();
        Assert.Equal(new[] { "MQTT_events", "MQTT_system_info" }, quarantined.Select(r => r.IngestionChannel));
        Assert.All(quarantined, r => Assert.Contains("HW-B", r.ErrorReason));
        Assert.All(quarantined, r => Assert.Equal("HW-A", r.SourceIdentifier));
    }

    private static Heimdall.Shared.Protos.Telemetry.AdsPlcMemoryBlock PlcBlock(string symbol, double rpm) => new()
    {
        AmsNetId = "5.80.201.44.1.1",
        AmsPort = 851,
        IndexGroup = 0x4020,
        SymbolName = symbol,
        PlcTypeName = "ST_Station",
        Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
        StructuredValue = new Heimdall.Shared.Protos.Telemetry.TelemetryValue
        {
            StructValue = new Heimdall.Shared.Protos.Telemetry.StructValue { Fields = { ["fSpindleRpm"] = new Heimdall.Shared.Protos.Telemetry.TelemetryValue { DoubleValue = rpm } } }
        }
    };

    [Fact]
    public async Task PlcMemoryBatch_IsIngestedBlockByBlock_NotAsOneBogusBlock()
    {
        var (service, provider, factory) = Host("plc-batch");
        await using var scope = provider;
        var batch = new Heimdall.Shared.Protos.Telemetry.AdsPlcMemoryBatch
        {
            MachineIdentifier = "HW-PLC",
            Hostname = "gateway-1",
            Timestamp = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow),
            Blocks = { PlcBlock("MAIN.Press.Telemetry", 1450), PlcBlock("MAIN.Feeder.Telemetry", 900) }
        };
        // protobuf reads either message as the other without an error: the kind is told by content.
        Assert.True(MqttIngestionHostedService.TryReadPlcMemoryBatch(batch.ToByteArray(), out var read));
        Assert.Equal(2, read.Blocks.Count);
        Assert.False(MqttIngestionHostedService.TryReadPlcMemoryBatch(PlcBlock("MAIN.Press.Telemetry", 1).ToByteArray(), out var none));
        Assert.Null(none);
        Assert.Null(MqttIngestionHostedService.PlcCoalesceKey("HW-PLC", batch.ToByteArray()));
        Assert.NotNull(MqttIngestionHostedService.PlcCoalesceKey("HW-PLC", PlcBlock("MAIN.Press.Telemetry", 1).ToByteArray()));

        await service.ProcessItemAsync(Item("HW-PLC", MqttTopics.PlcMemoryChannel, batch), CancellationToken.None);

        await using var check = factory.CreateDbContext();
        var pc = await check.ClientPcs.AsNoTracking().SingleAsync();
        var descriptor = pc.SystemMetadata!.RootElement.GetProperty("AdsPlcMemory");
        Assert.Equal("5.80.201.44.1.1", descriptor.GetProperty("AmsNetId").GetString()); // a block's, not the batch's machine identifier
        Assert.Equal("MAIN.Feeder.Telemetry", descriptor.GetProperty("SymbolName").GetString());
        Assert.Empty(await check.MalformedTelemetryRecords.ToListAsync());

        // A batch naming another device than its topic is refused like any other payload.
        batch.MachineIdentifier = "HW-OTHER";
        await service.ProcessItemAsync(Item("HW-PLC", MqttTopics.PlcMemoryChannel, batch), CancellationToken.None);
        await using var after = factory.CreateDbContext();
        Assert.Contains("HW-OTHER", (await after.MalformedTelemetryRecords.SingleAsync()).ErrorReason);
    }

    [Fact]
    public async Task Message_WithoutPayloadIdentity_IsIngestedUnderTheTopicsDevice()
    {
        var (service, provider, factory) = Host("payload-empty");
        await using var _ = provider;
        await service.ProcessItemAsync(Item("HW-A", MqttTopics.SystemInfoChannel, new SystemInfoRequest
        {
            Hostname = "ipc-a",
            MacAddress = "02:00:00:00:00:0A",
            LastOnline = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
        }), CancellationToken.None);
        await using var check = factory.CreateDbContext();
        Assert.Equal("HW-A", (await check.ClientPcs.SingleAsync()).MachineIdentifier);
    }

    [Fact]
    public async Task Quarantine_StoresAtMost64KiB_OfAPayload()
    {
        var (service, provider, factory) = Host("payload-cap");
        await using var _ = provider;
        var junk = new byte[1024 * 1024];
        Random.Shared.NextBytes(junk);
        await service.ProcessItemAsync(new MqttIngestionItem("HW-A", "heimdall/devices/HW-A/telemetry", MqttTopics.TelemetryChannel, junk, null, DateTimeOffset.UtcNow),
            CancellationToken.None);
        await using var check = factory.CreateDbContext();
        var record = await check.MalformedTelemetryRecords.SingleAsync();
        Assert.True(record.RawPayload.Length <= MalformedTelemetryRecord.MaxStoredPayloadChars);
        Assert.Contains("1048576 bytes", record.ErrorReason);
    }

    [Fact]
    public async Task AutoRegistration_IsLimitedPerMinute_AndByTheUnassignedTotal()
    {
        var factory = TestSupport.NewFactory("auto-registration");
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var gate = new UnassignedClientPcGate(new DeviceAutoRegistrationOptions { MaxPerMinute = 2, MaxUnassigned = 3 },
            NullLogger<UnassignedClientPcGate>.Instance, clock);
        var ingestion = (AppDbContext db) => new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance,
            new ControllerRepository(db), factory, new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build(),
            autoRegistration: gate);

        async Task<bool> Report(int n)
        {
            await using var db = factory.CreateDbContext();
            var response = await ingestion(db).ProcessSystemInfoAsync(new SystemInfoRequest
            {
                Hostname = $"ipc-{n}",
                MachineIdentifier = $"HW-{n}",
                MacAddress = $"02:00:00:00:01:{n:X2}",
                LastOnline = Timestamp.FromDateTimeOffset(clock.GetUtcNow())
            });
            return response.Success;
        }

        Assert.True(await Report(1));
        Assert.True(await Report(2));
        Assert.False(await Report(3));          // third new device within a minute
        Assert.True(await Report(1));           // known devices are not limited
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await Report(3));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await Report(4));          // three unassigned PCs exist
        await using (var db = factory.CreateDbContext())
        {
            (await db.ClientPcs.FirstAsync(p => p.MachineIdentifier == "HW-1")).OrganizationId = "org-a";
            await db.SaveChangesAsync();
        }
        Assert.True(await Report(4));           // an administrator assigned one
        Assert.Equal(2, gate.Refused);

        // The PLC path is bounded by the same gate.
        clock.Advance(TimeSpan.FromMinutes(1));
        await using (var db = factory.CreateDbContext())
        {
            Assert.False(await ingestion(db).ProcessPlcMemoryAsync("HW-PLC-ONLY", new Heimdall.Shared.Protos.Telemetry.AdsPlcMemoryBlock { SymbolName = "MAIN.x" }));
            Assert.False(await db.ClientPcs.AnyAsync(p => p.MachineIdentifier == "HW-PLC-ONLY"));
        }
    }

    [Fact]
    public async Task AutoRegistrationSlot_OfAFailedInsert_IsGivenBack()
    {
        var factory = TestSupport.NewFactory("auto-registration-release");
        await using var db = factory.CreateDbContext();
        var gate = new UnassignedClientPcGate(new DeviceAutoRegistrationOptions { MaxPerMinute = 1 }, NullLogger<UnassignedClientPcGate>.Instance);
        Assert.True(await gate.TryAdmitAsync(db, "HW-1"));
        Assert.False(await gate.TryAdmitAsync(db, "HW-2"));
        gate.ReleaseAdmission();
        Assert.True(await gate.TryAdmitAsync(db, "HW-2"));
    }

    private static async Task PlcFirstDevices_RegisterWithoutAMacAddress_AndTheirSystemInfoFillsItIn(TestDbContextFactory factory)
    {
        var ingestion = (AppDbContext db) => new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance,
            new ControllerRepository(db), factory, new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build());
        // Two devices whose PLC values arrive before their first system info: both are registered (the second one
        // used to collide with the first's fixed placeholder MAC on the unique index and was dropped).
        foreach (var device in new[] { "HW-PLC-1", "HW-PLC-2" })
        {
            await using var db = factory.CreateDbContext();
            Assert.True(await ingestion(db).ProcessPlcMemoryAsync(device, new Heimdall.Shared.Protos.Telemetry.AdsPlcMemoryBlock { SymbolName = "MAIN.x", AmsNetId = "5.1.2.3.1.1" }));
        }
        await using (var check = factory.CreateDbContext())
        {
            var macs = await check.ClientPcs.AsNoTracking().Where(p => p.MachineIdentifier!.StartsWith("HW-PLC-")).Select(p => p.MacAddress).ToListAsync();
            Assert.Equal(new[] { "", "" }, macs);
        }

        await using (var db = factory.CreateDbContext())
        {
            var response = await ingestion(db).ProcessSystemInfoAsync(new SystemInfoRequest
            {
                Hostname = "ipc-plc-1",
                MachineIdentifier = "HW-PLC-1",
                MacAddress = "02:00:00:00:07:01",
                LastOnline = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
            });
            Assert.True(response.Success);
        }
        await using (var check = factory.CreateDbContext())
        {
            Assert.Equal("02:00:00:00:07:01", (await check.ClientPcs.AsNoTracking().SingleAsync(p => p.MachineIdentifier == "HW-PLC-1")).MacAddress);
        }
    }

    [Fact]
    public Task PlcFirstDevices_RegisterWithoutAMacAddress() =>
        PlcFirstDevices_RegisterWithoutAMacAddress_AndTheirSystemInfoFillsItIn(TestSupport.NewFactory("plc-first"));

    [PostgresFact]
    public async Task PlcFirstDevices_RegisterWithoutAMacAddress_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_plc_first");
        await PlcFirstDevices_RegisterWithoutAMacAddress_AndTheirSystemInfoFillsItIn(
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options));
    }
}
