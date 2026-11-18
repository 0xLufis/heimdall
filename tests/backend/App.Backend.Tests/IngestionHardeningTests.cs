using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using App.Backend.Api.Services.Plugins;
using App.Infrastructure.Repositories;
using App.Infrastructure.Security;
using App.Shared.Data;
using App.Shared.Entities;
using App.Contracts.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>Monotonic controller LastOnline and the refusal to sign with a temporary key outside Development / Test.</summary>
public class IngestionHardeningTests
{
    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"ingest-hardening-{Guid.NewGuid()}").Options);

    [Fact]
    public async Task Upsert_DoesNotMoveLastOnlineBackwards()
    {
        await using var db = NewDb();
        var repo = new ControllerRepository(db);
        var fresh = DateTimeOffset.UtcNow;

        await repo.UpsertReportedDeviceAsync(new ClientPc { MacAddress = "00:11:22:33:44:55", Hostname = "ipc-1", LastOnline = fresh });
        // A spool drain replays an older heartbeat after the newer one.
        var stored = (await repo.UpsertReportedDeviceAsync(new ClientPc { MacAddress = "00:11:22:33:44:55", Hostname = "ipc-1", LastOnline = fresh.AddMinutes(-30) })).ClientPc;
        Assert.Equal(fresh, stored.LastOnline);

        var newer = fresh.AddSeconds(5);
        stored = (await repo.UpsertReportedDeviceAsync(new ClientPc { MacAddress = "00:11:22:33:44:55", Hostname = "ipc-1", LastOnline = newer })).ClientPc;
        Assert.Equal(newer, stored.LastOnline);
    }

    private static async Task<DateTimeOffset?> ReportedLastOnlineAsync(TestDbContextFactory factory, DateTimeOffset agentClock, DateTimeOffset receivedAt)
    {
        await using (var db = factory.CreateDbContext())
        {
            var ingestion = new App.Backend.Api.Services.TelemetryIngestionService(NullLogger<App.Backend.Api.Services.TelemetryIngestionService>.Instance,
                new ControllerRepository(db), factory, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" },
                new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            var response = await ingestion.ProcessSystemInfoAsync(new App.Shared.Protos.SystemInfoRequest
            {
                Hostname = "ipc-clock", MachineIdentifier = "HMD-CLOCK-" + factory.GetHashCode(), MacAddress = "02:00:00:00:06:01",
                LastOnline = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(agentClock), Replayed = false
            }, receivedAt: receivedAt);
            Assert.True(response.Success, response.Message);
        }
        await using var check = factory.CreateDbContext();
        return (await check.ClientPcs.AsNoTracking().SingleAsync()).LastOnline;
    }

    [Theory]
    [InlineData(-10)]  // the agent's clock is ten minutes slow: it used to look offline while reporting
    [InlineData(60)]   // an hour fast: it used to stay "online" for an hour after it stopped
    public async Task LastOnline_IsTheReceiveTime_WhateverTheAgentsClock(int agentClockMinutes)
    {
        var factory = TestSupport.NewFactory("last-online-clock");
        var arrival = DateTimeOffset.UtcNow;
        var skew = TimeSpan.FromMinutes(agentClockMinutes);

        Assert.Equal(arrival, await ReportedLastOnlineAsync(factory, arrival + skew, arrival));
        Assert.Equal(arrival.AddSeconds(10), await ReportedLastOnlineAsync(factory, arrival + skew + TimeSpan.FromSeconds(10), arrival.AddSeconds(10)));
    }

    [Fact]
    public async Task AgentWhoseFastClockWasCorrected_IsSeenAtOnce()
    {
        var factory = TestSupport.NewFactory("last-online-corrected");
        var arrival = DateTimeOffset.UtcNow;
        Assert.Equal(arrival, await ReportedLastOnlineAsync(factory, arrival.AddHours(1), arrival));
        // NTP fixed the clock: the next report counts at once, not only after real time passed the fast clock's stamp.
        Assert.Equal(arrival.AddSeconds(10), await ReportedLastOnlineAsync(factory, arrival.AddSeconds(10), arrival.AddSeconds(10)));
        // A timestamp no DateTime can hold does not fail the report either.
        await using var db = factory.CreateDbContext();
        var ingestion = new App.Backend.Api.Services.TelemetryIngestionService(NullLogger<App.Backend.Api.Services.TelemetryIngestionService>.Instance,
            new ControllerRepository(db), factory, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" },
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        Assert.True((await ingestion.ProcessSystemInfoAsync(new App.Shared.Protos.SystemInfoRequest
        {
            Hostname = "ipc-clock", MachineIdentifier = "HMD-CLOCK-" + factory.GetHashCode(), MacAddress = "02:00:00:00:06:01",
            LastOnline = new Google.Protobuf.WellKnownTypes.Timestamp { Seconds = long.MaxValue }
        }, receivedAt: arrival.AddSeconds(20))).Success);
    }

    [Theory]
    [InlineData("10.0.0.5", "10.0.0.5")]
    [InlineData(" 192.168.1.20 ", "192.168.1.20")]
    [InlineData("FE80::1", "fe80::1")]
    [InlineData("::ffff:10.0.0.1", "::ffff:10.0.0.1")]
    [InlineData("10.1", null)]                  // an IPv4 shorthand some parsers accept
    [InlineData("010.0.0.1", null)]             // octal to others
    [InlineData("256.0.0.1", null)]
    [InlineData("fe80::1%eth0", null)]          // a zone is not an address
    [InlineData("ipc-07.plant.local", null)]    // a host name is not an IP address
    [InlineData("10.1.2.3\ndrivestoredirect:s:*", null)]
    [InlineData("10.1.2.3?port=1&x=", null)]
    [InlineData("", null)]
    public void IpAddressLiteral_AcceptsPlainIpv4AndIpv6Only(string reported, string? stored) =>
        Assert.Equal(stored, App.Contracts.Sanitization.IpAddressLiteral.Normalize(System.Text.RegularExpressions.Regex.Unescape(reported)));

    [Fact]
    public async Task ReportedIpAddress_IsStoredOnlyWhenItIsAnIpLiteral()
    {
        var factory = TestSupport.NewFactory("reported-ip");
        async Task<ClientPc> ReportAsync(string? ipJson)
        {
            var request = new App.Shared.Protos.SystemInfoRequest
            {
                Hostname = "ipc-ip", MachineIdentifier = "HMD-IP", MacAddress = "02:00:00:00:19:01",
                LastOnline = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
            };
            var os = ipJson == null ? "{\"OsVersion\":\"Windows 11\"}" : "{\"OsVersion\":\"Windows 11\",\"IPAddress\":" + ipJson + "}";
            request.Components.Add(new App.Shared.Protos.InventoryComponent { Name = "Software", Type = "software", Technology = "Agent", DataJson = os });
            await using (var db = factory.CreateDbContext())
            {
                var ingestion = new App.Backend.Api.Services.TelemetryIngestionService(NullLogger<App.Backend.Api.Services.TelemetryIngestionService>.Instance,
                    new ControllerRepository(db), factory, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" },
                    new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
                Assert.True((await ingestion.ProcessSystemInfoAsync(request)).Success);
            }
            await using var check = factory.CreateDbContext();
            return await check.ClientPcs.AsNoTracking().SingleAsync();
        }

        // What a compromised agent would send to inject settings into the .rdp file the dashboard offers.
        var injected = await ReportAsync(System.Text.Json.JsonSerializer.Serialize("10.1.2.3\ndrivestoredirect:s:*\nfull address:s:rdp.attacker.example"));
        Assert.Null(injected.IpAddress);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, injected.SystemMetadata!.RootElement.GetProperty("IPAddress").ValueKind);

        var valid = await ReportAsync("\"FE80::1\"");
        Assert.Equal("fe80::1", valid.IpAddress);
        Assert.Equal("fe80::1", valid.SystemMetadata!.RootElement.GetProperty("IPAddress").GetString());

        // A later report without a usable address keeps the valid one.
        Assert.Equal("fe80::1", (await ReportAsync("42")).IpAddress);

        // A value stored before addresses were checked is cleared by the next report.
        await using (var db = factory.CreateDbContext())
        {
            (await db.ClientPcs.SingleAsync()).IpAddress = "10.1.2.3\nfull address:s:evil";
            await db.SaveChangesAsync();
        }
        Assert.Null((await ReportAsync(null)).IpAddress);
    }

    private static ClientPc Report(DateTimeOffset at, string cpuModel = "i7", string ip = "10.0.0.5", double cpuLoad = 12) => new()
    {
        MacAddress = "00:11:22:33:44:66",
        Hostname = "ipc-2",
        MachineIdentifier = "HMD-2",
        IpAddress = ip,
        LastOnline = at,
        FreeDiskSpace = new DiskSpaceInfo { TotalFreeGB = 100 - cpuLoad },
        ResourceAverages = new ResourceAverages { CpuUsageAverage = cpuLoad },
        SystemMetadata = System.Text.Json.JsonDocument.Parse("{\"OsVersion\":\"Windows 11\"}"),
        InventoryItems = new List<BaseInventoryItem>
        {
            new PcHardware { Id = Guid.NewGuid(), Name = "CPU", Type = cpuModel, Metadata = System.Text.Json.JsonDocument.Parse("{\"Cores\":8}") }
        }
    };

    [Fact]
    public async Task Upsert_ReportsInventoryChangesOnly_NotLiveValues()
    {
        await using var db = NewDb();
        var repo = new ControllerRepository(db);
        var at = DateTimeOffset.UtcNow;

        Assert.True((await repo.UpsertReportedDeviceAsync(Report(at))).InventoryChanged);
        // Same inventory, new heartbeat, disk and CPU load: stored, but no inventory change.
        var heartbeat = await repo.UpsertReportedDeviceAsync(Report(at.AddSeconds(10), cpuLoad: 55));
        Assert.False(heartbeat.InventoryChanged);
        Assert.Equal(55, heartbeat.ClientPc.ResourceAverages!.CpuUsageAverage);
        Assert.Equal(at.AddSeconds(10), heartbeat.ClientPc.LastOnline);

        Assert.True((await repo.UpsertReportedDeviceAsync(Report(at.AddSeconds(20), ip: "10.0.0.6"))).InventoryChanged);
        Assert.True((await repo.UpsertReportedDeviceAsync(Report(at.AddSeconds(30), cpuModel: "i9", ip: "10.0.0.6"))).InventoryChanged);
        Assert.False((await repo.UpsertReportedDeviceAsync(Report(at.AddSeconds(40), cpuModel: "i9", ip: "10.0.0.6"))).InventoryChanged);
    }

    /// <summary>
    /// A report of an agent with a PLC driver, as the mapper stores it: the driver health in system_metadata and the
    /// industrial-OT component (health, live OPC UA values, the report's trigger) as a hardware row.
    /// </summary>
    private static ClientPc PlcReport(DateTimeOffset at, long reads, string trigger, string state = "Connected", double temperature = 61.5,
        long pubSubMessages = 10, string pubSubMetaData = "Line1 1.0")
    {
        var report = Report(at);
        var pubSub = new System.Text.Json.Nodes.JsonObject
        {
            ["MessagesReceived"] = pubSubMessages, ["DataSetMessages"] = pubSubMessages, ["MetaDataMessages"] = 1, ["Filtered"] = 0, ["DecodeErrors"] = 0,
            ["SecuredRefused"] = 0, ["AwaitingMetaData"] = 0, ["SequenceGaps"] = 0, ["LastMessageAt"] = at, ["LastDataSetAt"] = at,
            ["MetaDataSource"] = "Publisher", ["MetaData"] = pubSubMetaData
        };
        System.Text.Json.Nodes.JsonObject Driver() => new()
        {
            ["Name"] = "line1", ["Kind"] = "OpcUaPubSub", ["Endpoint"] = "opc.udp://239.0.0.1:4840", ["State"] = state, ["Connected"] = state == "Connected",
            ["LastConnectedAt"] = at.AddMinutes(-5), ["LastReadAt"] = at, ["LastPublishedAt"] = at, ["ReadCount"] = reads, ["ErrorCount"] = reads / 100,
            ["ReconnectCount"] = 1, ["PublishCount"] = reads, ["LastError"] = null, ["LastErrorAt"] = null, ["Detail"] = null, ["PointsConfigured"] = 3,
            ["PointsGood"] = 3, ["PubSub"] = pubSub.DeepClone()
        };
        report.SystemMetadata = System.Text.Json.JsonDocument.Parse(new System.Text.Json.Nodes.JsonObject
        {
            ["OsVersion"] = "Windows 11", ["TwinCAT_ADS_State"] = "DISABLED", ["PlcDrivers"] = new System.Text.Json.Nodes.JsonArray(Driver())
        }.ToJsonString());
        report.InventoryItems.Add(new PcHardware
        {
            Id = Guid.NewGuid(), Name = "IndustrialOT", Type = "ot_runtime",
            Metadata = System.Text.Json.JsonDocument.Parse(new System.Text.Json.Nodes.JsonObject
            {
                ["AdsAmsNetId"] = "", ["AdsPort"] = 0, ["AdsState"] = "DISABLED", ["AdsSymbols"] = new System.Text.Json.Nodes.JsonObject(),
                ["OpcEndpoint"] = "", ["OpcConnected"] = false,
                ["OpcNodes"] = new System.Text.Json.Nodes.JsonObject { ["line1/TemperatureC"] = temperature },
                ["PlcDrivers"] = new System.Text.Json.Nodes.JsonArray(Driver()), ["LastTriggerReason"] = trigger, ["TriggerPriority"] = "Normal"
            }.ToJsonString())
        });
        return report;
    }

    [Fact]
    public async Task Upsert_PlcDriverCountersTriggerAndLiveValues_AreStored_ButNoInventoryChange()
    {
        // Follow-up plc-health-churn: the driver counters and timestamps, the report's trigger and the live PLC values change
        // with every report, so every report of an agent with a PLC driver invalidated the inventory caches and broadcast
        // InventoryUpdated.
        await using var db = NewDb();
        var repo = new ControllerRepository(db);
        var at = DateTimeOffset.UtcNow;
        Assert.True((await repo.UpsertReportedDeviceAsync(PlcReport(at, reads: 100, trigger: "Heartbeat"))).InventoryChanged);

        var next = await repo.UpsertReportedDeviceAsync(PlcReport(at.AddSeconds(10), reads: 250, trigger: "PLC state changed", temperature: 63.1, pubSubMessages: 40));
        Assert.False(next.InventoryChanged);
        // Stored all the same: the client panel reads the counters from the list.
        var stored = next.ClientPc.SystemMetadata!.RootElement.GetProperty("PlcDrivers")[0];
        Assert.Equal(250, stored.GetProperty("ReadCount").GetInt64());
        Assert.Equal(40, stored.GetProperty("PubSub").GetProperty("MessagesReceived").GetInt64());
        var ot = next.ClientPc.InventoryItems.OfType<PcHardware>().Single(h => h.Name == "IndustrialOT").Metadata!.RootElement;
        Assert.Equal("PLC state changed", ot.GetProperty("LastTriggerReason").GetString());
        Assert.Equal(63.1, ot.GetProperty("OpcNodes").GetProperty("line1/TemperatureC").GetDouble());

        // What describes the connection still counts: its state, and the PubSub metadata in use.
        Assert.True((await repo.UpsertReportedDeviceAsync(PlcReport(at.AddSeconds(20), reads: 300, trigger: "Heartbeat", state: "Reconnecting"))).InventoryChanged);
        Assert.False((await repo.UpsertReportedDeviceAsync(PlcReport(at.AddSeconds(30), reads: 310, trigger: "Heartbeat", state: "Reconnecting"))).InventoryChanged);
        Assert.True((await repo.UpsertReportedDeviceAsync(PlcReport(at.AddSeconds(40), reads: 320, trigger: "Heartbeat", state: "Reconnecting", pubSubMetaData: "Line1 2.0"))).InventoryChanged);
        // And a real inventory change next to new counters.
        var cpu = PlcReport(at.AddSeconds(50), reads: 330, trigger: "Heartbeat", state: "Reconnecting", pubSubMetaData: "Line1 2.0");
        ((PcHardware)cpu.InventoryItems[0]).Type = "i9";
        Assert.True((await repo.UpsertReportedDeviceAsync(cpu)).InventoryChanged);
    }

    [Fact]
    public void VolatileReportFields_LeaveOutOnlyTheVolatileParts()
    {
        var a = System.Text.Json.JsonDocument.Parse("""{"PlcDrivers":[{"Name":"x","State":"Connected","ReadCount":1,"PubSub":{"Filtered":1,"MetaData":"m 1.0"}}],"LastTriggerReason":"a","OsVersion":"W"}""");
        var b = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"W","LastTriggerReason":"b","PlcDrivers":[{"State":"Connected","Name":"x","ReadCount":9,"PubSub":{"MetaData":"m 1.0","Filtered":7}}]}""");
        Assert.True(App.Contracts.Inventory.VolatileReportFields.SameIgnoringVolatile(a, b));
        var otherOs = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"X","LastTriggerReason":"b","PlcDrivers":[{"State":"Connected","Name":"x","ReadCount":9,"PubSub":{"MetaData":"m 1.0","Filtered":7}}]}""");
        Assert.False(App.Contracts.Inventory.VolatileReportFields.SameIgnoringVolatile(a, otherOs));
        var secondDriver = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"W","PlcDrivers":[{"Name":"x","State":"Connected"},{"Name":"y","State":"Connected"}]}""");
        Assert.False(App.Contracts.Inventory.VolatileReportFields.SameIgnoringVolatile(a, secondDriver));
        Assert.True(App.Contracts.Inventory.VolatileReportFields.SameIgnoringVolatile(null, null));
        Assert.False(App.Contracts.Inventory.VolatileReportFields.SameIgnoringVolatile(a, null));
        // Not an object (a list component): compared as it is.
        Assert.False(App.Contracts.Inventory.VolatileReportFields.SameIgnoringVolatile(System.Text.Json.JsonDocument.Parse("[1]"), System.Text.Json.JsonDocument.Parse("[2]")));
    }

    [Fact]
    public async Task Upsert_ComparesStoredJsonByValue_NotByJsonbsCanonicalText()
    {
        await using var db = NewDb();
        // What PostgreSQL hands back for a jsonb column: keys reordered, ": " and ", " separators, its own number and
        // string notation (the in-memory provider stores the text as given).
        db.ClientPcs.Add(new ClientPc
        {
            Id = Guid.NewGuid(), Name = "ipc-2", Hostname = "ipc-2", MacAddress = "00:11:22:33:44:66", MachineIdentifier = "HMD-2",
            IpAddress = "10.0.0.5",
            SystemMetadata = System.Text.Json.JsonDocument.Parse("""{"Domain": "PLANT", "OsVersion": "Windows 11 é"}"""),
            InventoryItems = new List<BaseInventoryItem>
            {
                new PcHardware { Id = Guid.NewGuid(), Name = "CPU", Type = "i7", Metadata = System.Text.Json.JsonDocument.Parse("""{"Load": 100, "Cores": 8, "Flags": ["avx", "sse4"]}""") }
            }
        });
        await db.SaveChangesAsync();

        // The agent's compact text with its own key order and notation, same values.
        var report = Report(DateTimeOffset.UtcNow);
        report.SystemMetadata = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"Windows 11 é","Domain":"PLANT"}""");
        ((PcHardware)report.InventoryItems[0]).Metadata = System.Text.Json.JsonDocument.Parse("""{"Cores":8,"Flags":["avx","sse4"],"Load":1E2}""");

        Assert.False((await new ControllerRepository(db).UpsertReportedDeviceAsync(report)).InventoryChanged);

        var changed = Report(DateTimeOffset.UtcNow);
        changed.SystemMetadata = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"Windows 11 é","Domain":"PLANT"}""");
        ((PcHardware)changed.InventoryItems[0]).Metadata = System.Text.Json.JsonDocument.Parse("""{"Cores":8,"Flags":["sse4","avx"],"Load":100}""");
        Assert.True((await new ControllerRepository(db).UpsertReportedDeviceAsync(changed)).InventoryChanged);
    }

    [PostgresFact]
    public async Task Upsert_UnchangedReport_IsNoInventoryChange_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_same_json");
        await using var dataSource = database.BackendDataSource();
        var at = DateTimeOffset.UtcNow;
        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            Assert.True((await new ControllerRepository(db).UpsertReportedDeviceAsync(Report(at))).InventoryChanged);
        }

        // A new context reads system_metadata and the hardware metadata back from jsonb.
        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            var heartbeat = Report(at.AddSeconds(10), cpuLoad: 40);
            heartbeat.SystemMetadata = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"Windows 11","Domain":"PLANT","Build":22631}""");
            ((PcHardware)heartbeat.InventoryItems[0]).Metadata = System.Text.Json.JsonDocument.Parse("""{"Model":"Core i7-1185G7","Cores":8,"Threads":16}""");
            Assert.True((await new ControllerRepository(db).UpsertReportedDeviceAsync(heartbeat)).InventoryChanged);
        }
        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            var heartbeat = Report(at.AddSeconds(20), cpuLoad: 55);
            heartbeat.SystemMetadata = System.Text.Json.JsonDocument.Parse("""{"OsVersion":"Windows 11","Domain":"PLANT","Build":22631}""");
            ((PcHardware)heartbeat.InventoryItems[0]).Metadata = System.Text.Json.JsonDocument.Parse("""{"Model":"Core i7-1185G7","Cores":8,"Threads":16}""");
            var result = await new ControllerRepository(db).UpsertReportedDeviceAsync(heartbeat);
            Assert.False(result.InventoryChanged);
            Assert.Equal(55, result.ClientPc.ResourceAverages!.CpuUsageAverage);
        }
    }

    [Fact]
    public async Task ReportedHardware_BelongsToTheClientPcsOrganization_AndFollowsItWhenThePcMoves()
    {
        var databaseName = $"ingest-hardware-org-{Guid.NewGuid()}";
        AppDbContext Db(string? scope = null) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(databaseName).Options) { CurrentOrganizationId = scope };
        var at = DateTimeOffset.UtcNow;
        await using (var db = Db())
        {
            db.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "ipc-2", MacAddress = "00:11:22:33:44:66", MachineIdentifier = "HMD-2", OrganizationId = "org-b" });
            await db.SaveChangesAsync();
        }

        await using (var db = Db())
        {
            await new ControllerRepository(db).UpsertReportedDeviceAsync(Report(at));
        }
        await using (var db = Db())
        {
            Assert.Equal("org-b", (await db.InventoryItems.OfType<PcHardware>().SingleAsync()).OrganizationId);
        }
        // Another tenant no longer reads the PC's hardware as a shared row; the owner still does.
        await using (var tenant = Db("org-a")) Assert.Empty(await tenant.InventoryItems.ToListAsync());
        await using (var owner = Db("org-b")) Assert.Single(await owner.InventoryItems.ToListAsync());

        // The PC moves to another organisation: its next report takes the stored hardware along.
        await using (var db = Db())
        {
            (await db.ClientPcs.SingleAsync()).OrganizationId = "org-c";
            await db.SaveChangesAsync();
        }
        await using (var db = Db())
        {
            Assert.True((await new ControllerRepository(db).UpsertReportedDeviceAsync(Report(at.AddSeconds(10)))).InventoryChanged);
        }
        await using (var db = Db())
        {
            Assert.Equal("org-c", (await db.InventoryItems.OfType<PcHardware>().SingleAsync()).OrganizationId);
        }
    }

    [PostgresFact]
    public async Task PcHardwareOrganizationBackfill_StampsStoredHardwareWithItsClientPcsOrganization_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_hw_backfill");
        await using var db = ScratchPostgresDatabase.Context(database.ConnectionString);
        var owned = new ClientPc { Id = Guid.NewGuid(), Name = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        var shared = new ClientPc { Id = Guid.NewGuid(), Name = "PC-G", MacAddress = "02:00:00:00:00:0C", MachineIdentifier = "m-g" };
        db.ClientPcs.AddRange(owned, shared);
        db.InventoryItems.AddRange(
            new PcHardware { Id = Guid.NewGuid(), Name = "CPU", ClientPcId = owned.Id },
            new PcHardware { Id = Guid.NewGuid(), Name = "RAM", ClientPcId = shared.Id, OrganizationId = "org-x" },
            // Only agent-reported hardware follows its PC: an operator's part attached to the PC keeps its owner.
            new HardwareComponent { Id = Guid.NewGuid(), Name = "Spare", ClientPcId = owned.Id, OrganizationId = "org-a" });
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlRawAsync(App.Shared.Migrations.PcHardwareOrganizationBackfill.PcHardwareOrganizationBackfillSql);

        var owners = await db.InventoryItems.AsNoTracking().ToDictionaryAsync(i => i.Name, i => i.OrganizationId);
        Assert.Equal("org-b", owners["CPU"]);
        Assert.Null(owners["RAM"]);
        Assert.Equal("org-a", owners["Spare"]);
    }

    private static PluginService ServiceIn(string environment)
    {
        // Registered packages are stored in plugin_packages: the scope needs a database.
        var databaseName = $"plugin-signing-{Guid.NewGuid():N}";
        var scopes = new ServiceCollection()
            .AddDbContext<App.Shared.Data.AppDbContext>(o => Microsoft.EntityFrameworkCore.InMemoryDbContextOptionsExtensions.UseInMemoryDatabase(o, databaseName))
            .BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var signer = CommandSigner.FromEnvironment(CommandSigner.AllowsTemporaryKey(environment));
        return new PluginService(scopes, NullLogger<PluginService>.Instance, signer, pki: null);
    }

    private static PluginManifest Manifest() => new() { PluginId = "sig-check", Name = "Sig check", Version = "1.0.0", Entrypoint = "main.py" };

    [Fact]
    public async Task Production_WithoutMasterKey_RefusesToSign()
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HEIMDALL_MASTER_PRIVATE_KEY"))) return; // a configured key signs everywhere
        var service = ServiceIn("Production");
        await Assert.ThrowsAsync<SigningKeyUnavailableException>(() =>
            service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "print(1)" }, sign: true));
    }

    [Fact]
    public async Task Development_WithoutMasterKey_SignsWithTemporaryKey()
    {
        var service = ServiceIn("Development");
        var registered = await service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "print(1)" }, sign: true);
        Assert.False(string.IsNullOrEmpty(registered.Signature));
    }
}
