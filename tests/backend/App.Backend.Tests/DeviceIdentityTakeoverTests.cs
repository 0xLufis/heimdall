using App.Backend.Api.Services;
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
/// Device identity (2026-11 security review, round 2): an agent report is matched to its client PC by machine
/// identifier only. A spoofed MAC address or host name never rewrites another device's identity (of any
/// organisation) nor drains its queued commands.
/// </summary>
public class DeviceIdentityTakeoverTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static async Task<(TestDbContextFactory Factory, ClientPc Victim)> VictimAsync(string prefix)
    {
        var factory = TestSupport.NewFactory(prefix);
        var victim = new ClientPc
        {
            Id = Guid.NewGuid(), Name = "PC-VICTIM", Hostname = "ipc-victim", MacAddress = "02:00:00:00:00:01",
            MachineIdentifier = "HMD-VICTIM", OrganizationId = "org-b", LastOnline = Now
        };
        await using var db = factory.CreateDbContext();
        db.ClientPcs.Add(victim);
        db.QueuedAgentCommands.Add(new QueuedAgentCommand
        {
            Id = Guid.NewGuid(), ClientPcId = victim.Id, Type = "UPDATE_CONFIG", Payload = "{\"secret\":\"s3cr3t\"}",
            TargetMachineIdentifier = "HMD-VICTIM", CreatedAt = Now, OrganizationId = "org-b"
        });
        await db.SaveChangesAsync();
        return (factory, victim);
    }

    private static TelemetryIngestionService Ingestion(TestDbContextFactory factory, App.Shared.Data.AppDbContext db) =>
        new(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
            new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build());

    [Fact]
    public async Task SpoofedMacAddress_IsRejected_AndNeitherRewritesTheVictimNorReceivesItsCommands()
    {
        var (factory, victim) = await VictimAsync("spoofed-mac");
        await using var db = factory.CreateDbContext();
        var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
        {
            Hostname = "attacker", MachineIdentifier = "HMD-ATTACKER", MacAddress = victim.MacAddress,
            LastOnline = Timestamp.FromDateTimeOffset(Now)
        });

        Assert.False(response.Success);
        Assert.Empty(response.Commands);
        await using var check = factory.CreateDbContext();
        var stored = await check.ClientPcs.AsNoTracking().SingleAsync();
        Assert.Equal(("HMD-VICTIM", "ipc-victim", "org-b"), (stored.MachineIdentifier, stored.Hostname, stored.OrganizationId));
        Assert.False((await check.QueuedAgentCommands.AsNoTracking().SingleAsync()).IsProcessed);
    }

    [Fact]
    public async Task SpoofedHostName_CreatesASeparateDevice_InsteadOfTakingOverTheVictim()
    {
        var (factory, victim) = await VictimAsync("spoofed-host");
        await using var db = factory.CreateDbContext();
        var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
        {
            Hostname = victim.Hostname, MachineIdentifier = "HMD-ATTACKER", MacAddress = "02:00:00:00:00:99",
            LastOnline = Timestamp.FromDateTimeOffset(Now)
        });

        Assert.True(response.Success);
        Assert.Empty(response.Commands);
        await using var check = factory.CreateDbContext();
        var pcs = await check.ClientPcs.AsNoTracking().OrderBy(p => p.Name).ToListAsync();
        Assert.Equal(2, pcs.Count);
        var stored = pcs.Single(p => p.Id == victim.Id);
        Assert.Equal(("HMD-VICTIM", "02:00:00:00:00:01", "org-b"), (stored.MachineIdentifier, stored.MacAddress, stored.OrganizationId));
        Assert.Null(pcs.Single(p => p.Id != victim.Id).OrganizationId);
        Assert.False((await check.QueuedAgentCommands.AsNoTracking().SingleAsync()).IsProcessed);
    }

    [Fact]
    public async Task TheDeviceItself_GetsItsCommands_AndMayChangeItsMacAddress()
    {
        var (factory, victim) = await VictimAsync("own-device");
        await using var db = factory.CreateDbContext();
        var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
        {
            Hostname = "ipc-victim-renamed", MachineIdentifier = "HMD-VICTIM", MacAddress = "02:00:00:00:00:02",
            LastOnline = Timestamp.FromDateTimeOffset(Now)
        });

        Assert.True(response.Success);
        Assert.Single(response.Commands);
        await using var check = factory.CreateDbContext();
        var stored = await check.ClientPcs.AsNoTracking().SingleAsync();
        Assert.Equal(("02:00:00:00:00:02", "ipc-victim-renamed", "org-b"), (stored.MacAddress, stored.Hostname, stored.OrganizationId));
    }

    [Fact]
    public async Task CommandsAddressedToAnotherMachineIdentifier_AreNotDelivered()
    {
        var (factory, victim) = await VictimAsync("command-target");
        await using (var seed = factory.CreateDbContext())
        {
            // Queued while the PC record belonged to another device (or without a target): stays queued.
            seed.QueuedAgentCommands.Add(new QueuedAgentCommand
            {
                Id = Guid.NewGuid(), ClientPcId = victim.Id, Type = "FILE_CHECK", Payload = "x", TargetMachineIdentifier = "HMD-OLD", CreatedAt = Now
            });
            seed.QueuedAgentCommands.Add(new QueuedAgentCommand
            {
                Id = Guid.NewGuid(), ClientPcId = victim.Id, Type = "FILE_CHECK", Payload = "y", TargetMachineIdentifier = null, CreatedAt = Now
            });
            await seed.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
        {
            Hostname = "ipc-victim", MachineIdentifier = "HMD-VICTIM", MacAddress = victim.MacAddress, LastOnline = Timestamp.FromDateTimeOffset(Now)
        });
        Assert.Equal("UPDATE_CONFIG", Assert.Single(response.Commands).Type);
        await using var check = factory.CreateDbContext();
        Assert.Equal(2, await check.QueuedAgentCommands.CountAsync(c => !c.IsProcessed));
    }

    [Fact]
    public async Task OperatorRegisteredPc_WithoutMachineIdentifier_IsAdoptedByItsFirstReport()
    {
        var factory = TestSupport.NewFactory("adopt");
        var registered = new ClientPc { Id = Guid.NewGuid(), Name = "IPC-NEW", Hostname = "ipc-new", MacAddress = "02:00:00:00:00:10", OrganizationId = "org-a" };
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(registered);
            await seed.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var result = await new ControllerRepository(db).UpsertReportedDeviceAsync(new ClientPc
        {
            MacAddress = "02:00:00:00:00:10", Hostname = "ipc-new", MachineIdentifier = "HMD-NEW", LastOnline = Now
        });
        Assert.False(result.Rejected);
        Assert.Equal(registered.Id, result.ClientPc.Id);
        Assert.Equal(("HMD-NEW", "org-a"), (result.ClientPc.MachineIdentifier, result.ClientPc.OrganizationId));

        // From then on another identifier with that MAC address is a conflict.
        Assert.True((await new ControllerRepository(db).UpsertReportedDeviceAsync(new ClientPc
        {
            MacAddress = "02:00:00:00:00:10", Hostname = "ipc-new", MachineIdentifier = "HMD-OTHER", LastOnline = Now
        })).Rejected);
    }

    [Fact]
    public async Task MacAddressOfAnotherPc_IsNotTaken_ByADeviceChangingItsAdapter()
    {
        var (factory, victim) = await VictimAsync("mac-move");
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "PC-A", Hostname = "ipc-a", MacAddress = "02:00:00:00:00:0A", MachineIdentifier = "HMD-A", OrganizationId = "org-a" });
            await seed.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var result = await new ControllerRepository(db).UpsertReportedDeviceAsync(new ClientPc
        {
            MacAddress = victim.MacAddress, Hostname = "ipc-a", MachineIdentifier = "HMD-A", LastOnline = Now
        });
        Assert.False(result.Rejected);
        Assert.Equal("02:00:00:00:00:0A", result.ClientPc.MacAddress);
        await using var check = factory.CreateDbContext();
        Assert.Equal("HMD-VICTIM", (await check.ClientPcs.AsNoTracking().SingleAsync(p => p.Id == victim.Id)).MachineIdentifier);
    }
}
