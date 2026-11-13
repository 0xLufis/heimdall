using System;
using System.Collections.Generic;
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
