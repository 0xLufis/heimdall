using Heimdall.Backend.Api.Services;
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
            Id = Guid.NewGuid(),
            Name = "PC-VICTIM",
            Hostname = "ipc-victim",
            MacAddress = "02:00:00:00:00:01",
            MachineIdentifier = "HMD-VICTIM",
            OrganizationId = "org-b",
            LastOnline = Now
        };
        await using var db = factory.CreateDbContext();
        db.ClientPcs.Add(victim);
        db.QueuedAgentCommands.Add(new QueuedAgentCommand
        {
            Id = Guid.NewGuid(),
            ClientPcId = victim.Id,
            Type = "UPDATE_CONFIG",
            Payload = "{\"secret\":\"s3cr3t\"}",
            TargetMachineIdentifier = "HMD-VICTIM",
            CreatedAt = Now,
            OrganizationId = "org-b"
        });
        await db.SaveChangesAsync();
        return (factory, victim);
    }

    private static TelemetryIngestionService Ingestion(TestDbContextFactory factory, Heimdall.Shared.Data.AppDbContext db) =>
        new(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
            new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build());

    [Fact]
    public async Task SpoofedMacAddress_IsRejected_AndNeitherRewritesTheVictimNorReceivesItsCommands()
    {
        var (factory, victim) = await VictimAsync("spoofed-mac");
        await using var db = factory.CreateDbContext();
        var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
        {
            Hostname = "attacker",
            MachineIdentifier = "HMD-ATTACKER",
            MacAddress = victim.MacAddress,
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
            Hostname = victim.Hostname,
            MachineIdentifier = "HMD-ATTACKER",
            MacAddress = "02:00:00:00:00:99",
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
            Hostname = "ipc-victim-renamed",
            MachineIdentifier = "HMD-VICTIM",
            MacAddress = "02:00:00:00:00:02",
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
                Id = Guid.NewGuid(),
                ClientPcId = victim.Id,
                Type = "FILE_CHECK",
                Payload = "x",
                TargetMachineIdentifier = "HMD-OLD",
                CreatedAt = Now
            });
            seed.QueuedAgentCommands.Add(new QueuedAgentCommand
            {
                Id = Guid.NewGuid(),
                ClientPcId = victim.Id,
                Type = "FILE_CHECK",
                Payload = "y",
                TargetMachineIdentifier = null,
                CreatedAt = Now
            });
            await seed.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
        {
            Hostname = "ipc-victim",
            MachineIdentifier = "HMD-VICTIM",
            MacAddress = victim.MacAddress,
            LastOnline = Timestamp.FromDateTimeOffset(Now)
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
            MacAddress = "02:00:00:00:00:10",
            Hostname = "ipc-new",
            MachineIdentifier = "HMD-NEW",
            LastOnline = Now
        });
        Assert.False(result.Rejected);
        Assert.Equal(registered.Id, result.ClientPc.Id);
        Assert.Equal(("HMD-NEW", "org-a"), (result.ClientPc.MachineIdentifier, result.ClientPc.OrganizationId));

        // From then on another identifier with that MAC address is a conflict.
        Assert.True((await new ControllerRepository(db).UpsertReportedDeviceAsync(new ClientPc
        {
            MacAddress = "02:00:00:00:00:10",
            Hostname = "ipc-new",
            MachineIdentifier = "HMD-OTHER",
            LastOnline = Now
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
            MacAddress = victim.MacAddress,
            Hostname = "ipc-a",
            MachineIdentifier = "HMD-A",
            LastOnline = Now
        });
        Assert.False(result.Rejected);
        Assert.Equal("02:00:00:00:00:0A", result.ClientPc.MacAddress);
        await using var check = factory.CreateDbContext();
        Assert.Equal("HMD-VICTIM", (await check.ClientPcs.AsNoTracking().SingleAsync(p => p.Id == victim.Id)).MachineIdentifier);
    }

    [Fact]
    public async Task MachineIdentifierOfAnotherOrganizationsDevice_CannotBeRegisteredAgain_ThroughTheApiOrTheAdImport()
    {
        var (factory, victim) = await VictimAsync("duplicate-identifier");
        // The tenant does not see org-b's PC, but its identifier is taken for every organisation.
        await using (var tenant = factory.CreateDbContext())
        {
            tenant.CurrentOrganizationId = "org-a";
            var controller = new Heimdall.Backend.Api.Controllers.V1.ClientPcController(new ControllerRepository(tenant),
                NullLogger<Heimdall.Backend.Api.Controllers.V1.ClientPcController>.Instance).As(TestSupport.Caller("org-a", "u-a", Heimdall.Contracts.Security.HeimdallRoles.Engineer));
            var refused = await controller.CreateClientPc(new ClientPc { Name = "IPC-FAKE", MacAddress = "02:00:00:00:00:AA", MachineIdentifier = " HMD-VICTIM " });
            Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(refused.Result);
            var created = await controller.CreateClientPc(new ClientPc { Name = "IPC-NEW", MacAddress = "02:00:00:00:00:AB", MachineIdentifier = " HMD-NEW " });
            var pc = Assert.IsType<ClientPc>(Assert.IsType<Microsoft.AspNetCore.Mvc.CreatedAtActionResult>(created.Result).Value);
            Assert.Equal("HMD-NEW", pc.MachineIdentifier);
        }

        const string ou = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp";
        var directory = new Heimdall.Backend.Api.Controllers.V1.ActiveDirectoryController(factory, NullLogger<Heimdall.Backend.Api.Controllers.V1.ActiveDirectoryController>.Instance);
        await directory.ApproveOrganizationalUnit(new Heimdall.Backend.Api.Dtos.AdOuApprovalRequest { OuPath = ou, AccessLevel = "read_write" });
        Heimdall.Backend.Api.Dtos.AdHostPreviewItem Host(string name, string mac, string identifier) =>
            new() { Hostname = name, Name = name, MacAddress = mac, MachineIdentifier = identifier, AdOuPath = ou };
        var taken = await directory.ImportHosts(new Heimdall.Backend.Api.Dtos.AdHostImportRequest { Hosts = { Host("CPC-01", "02:00:00:00:00:C1", "HMD-VICTIM") } });
        Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(taken).StatusCode);
        var twice = await directory.ImportHosts(new Heimdall.Backend.Api.Dtos.AdHostImportRequest
        {
            Hosts = { Host("CPC-02", "02:00:00:00:00:C2", "HMD-TWIN"), Host("CPC-03", "02:00:00:00:00:C3", "HMD-TWIN") }
        });
        Assert.Equal(409, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(twice).StatusCode);
        await using var check = factory.CreateDbContext();
        Assert.Single(await check.ClientPcs.Where(p => p.MachineIdentifier == "HMD-VICTIM").ToListAsync());
        Assert.False(await check.ClientPcs.AnyAsync(p => p.Hostname!.StartsWith("CPC-")));
    }

    [Fact]
    public async Task Reports_MatchOneClientPcDeterministically_EvenIfTwoHoldTheIdentifier()
    {
        // The unique index makes this impossible on PostgreSQL; the in-memory store does not enforce it.
        var (factory, victim) = await VictimAsync("deterministic-match");
        var lower = new Guid("00000000-0000-0000-0000-000000000001");
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = lower, Name = "PC-TWIN", Hostname = "ipc-twin", MacAddress = "02:00:00:00:00:77", MachineIdentifier = "HMD-VICTIM", OrganizationId = "org-a" });
            await seed.SaveChangesAsync();
        }
        for (var i = 0; i < 3; i++)
        {
            await using var db = factory.CreateDbContext();
            var result = await new ControllerRepository(db).UpsertReportedDeviceAsync(new ClientPc
            {
                MacAddress = victim.MacAddress,
                Hostname = "ipc-victim",
                MachineIdentifier = "HMD-VICTIM",
                LastOnline = Now.AddSeconds(i + 1)
            });
            Assert.Equal(lower, result.ClientPc.Id);
        }
    }
}
