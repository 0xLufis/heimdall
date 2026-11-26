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

    private static Heimdall.Backend.Api.Controllers.V1.ClientPcController Registrar(Heimdall.Shared.Data.AppDbContext db, string? scope)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = TestSupport.Caller(scope, "u-reg", scope == null ? Heimdall.Contracts.Security.HeimdallRoles.SystemAdmin : Heimdall.Contracts.Security.HeimdallRoles.Engineer) };
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = scope ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
        return new Heimdall.Backend.Api.Controllers.V1.ClientPcController(new ControllerRepository(db), NullLogger<Heimdall.Backend.Api.Controllers.V1.ClientPcController>.Instance)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
        };
    }

    [Fact]
    public async Task ADeviceAnOrganisationPreRegistered_IsNotCaptured_ByItsFirstReport_UntilASystemAdministratorConfirms()
    {
        // Security review r9 B-4: org-a registers the MAC address of a device another site is rolling out; the device's
        // first report used to adopt that row, and with it the device landed in org-a (reports, commands).
        var factory = TestSupport.NewFactory("preregistered-claim");
        await using (var tenant = factory.CreateDbContext())
        {
            tenant.CurrentOrganizationId = "org-a";
            Assert.IsType<Microsoft.AspNetCore.Mvc.CreatedAtActionResult>((await Registrar(tenant, "org-a").CreateClientPc(
                new ClientPc { Name = "captured?", MacAddress = "02:00:00:00:00:31" })).Result);
        }

        await using (var ingest = factory.CreateDbContext())
        {
            var report = await new ControllerRepository(ingest).UpsertReportedDeviceAsync(new ClientPc
            {
                MacAddress = "02:00:00:00:00:31",
                Hostname = "ipc-site-b",
                MachineIdentifier = "HMD-SITE-B",
                LastOnline = Now
            });
            Assert.False(report.Rejected);
            Assert.Equal("org-a", report.PendingOrganizationClaim);
            Assert.Null(report.ClientPc.OrganizationId);
        }
        Guid pcId;
        await using (var check = factory.CreateDbContext())
        {
            var stored = await check.ClientPcs.SingleAsync(p => p.MachineIdentifier == "HMD-SITE-B");
            pcId = stored.Id;
            Assert.Null(stored.OrganizationId);
            // Later reports keep the claim (a server-managed key) and do not hand the PC to org-a either.
            Assert.Equal("org-a", Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(stored.SystemMetadata));
        }
        await using (var ingest = factory.CreateDbContext())
        {
            var again = await new ControllerRepository(ingest).UpsertReportedDeviceAsync(new ClientPc
            {
                MacAddress = "02:00:00:00:00:31",
                Hostname = "ipc-site-b",
                MachineIdentifier = "HMD-SITE-B",
                LastOnline = Now.AddMinutes(1),
                SystemMetadata = System.Text.Json.JsonDocument.Parse("{\"OperatingSystem\":\"Windows\"}")
            }, scope: new ReportedInventoryScope(new HashSet<string>(), Heimdall.Contracts.Inventory.AgentMetadataSlices.All));
            Assert.Null(again.ClientPc.OrganizationId);
            Assert.Null(again.PendingOrganizationClaim);
            Assert.Equal("org-a", Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(again.ClientPc.SystemMetadata));
        }

        // A system administrator confirms (or decides otherwise): the claim is settled.
        await using (var admin = factory.CreateDbContext())
        {
            var moved = await Heimdall.Backend.Api.Services.ClientPcOrganizationMover.MoveAsync(admin, pcId, "org-a", "u-root", "Root");
            Assert.NotNull(moved);
        }
        await using (var check = factory.CreateDbContext())
        {
            var stored = await check.ClientPcs.SingleAsync(p => p.Id == pcId);
            Assert.Equal("org-a", stored.OrganizationId);
            Assert.Null(Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(stored.SystemMetadata));
        }

        // A platform administrator's registration for an organisation is not a claim: adopted into it at once.
        await using (var platform = factory.CreateDbContext())
        {
            Assert.IsType<Microsoft.AspNetCore.Mvc.CreatedAtActionResult>((await Registrar(platform, null).CreateClientPc(
                new ClientPc { Name = "trusted", MacAddress = "02:00:00:00:00:32", OrganizationId = "org-a" })).Result);
        }
        await using (var ingest = factory.CreateDbContext())
        {
            var report = await new ControllerRepository(ingest).UpsertReportedDeviceAsync(new ClientPc
            {
                MacAddress = "02:00:00:00:00:32",
                Hostname = "ipc-a",
                MachineIdentifier = "HMD-A",
                LastOnline = Now
            });
            Assert.Equal("org-a", report.ClientPc.OrganizationId);
        }
    }

    private static Heimdall.Backend.Api.Controllers.V1.ActiveDirectoryController DirectoryAs(TestDbContextFactory factory, string? scope)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = TestSupport.Caller(scope, "u-it", Heimdall.Contracts.Security.HeimdallRoles.ItAdmin) };
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = scope ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
        return new Heimdall.Backend.Api.Controllers.V1.ActiveDirectoryController(factory, NullLogger<Heimdall.Backend.Api.Controllers.V1.ActiveDirectoryController>.Instance)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
        };
    }

    [Fact]
    public async Task AHostATenantImportsFromTheDirectory_IsAPreRegistration_NotACapture()
    {
        // Security review r10 A3-1: the AD import created the PC in the importer's organisation with LastOnline = now, so
        // the claim rule never ran and the device's first report landed in the importer's organisation. An empty OU path
        // skipped the OU approval.
        var factory = TestSupport.NewFactory("ad-import-claim");
        const string ou = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp";
        var directory = DirectoryAs(factory, "org-a");
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await directory.ApproveOrganizationalUnit(
            new Heimdall.Backend.Api.Dtos.AdOuApprovalRequest { OuPath = ou, AccessLevel = "read_write" }));
        Heimdall.Backend.Api.Dtos.AdHostImportRequest Import(string hostname, string mac, string identifier, string ouPath, string ip = "") =>
            new() { Hosts = { new() { Hostname = hostname, Name = hostname, MacAddress = mac, MachineIdentifier = identifier, AdOuPath = ouPath, IpAddress = ip } } };

        // No OU path: refused, nothing stored.
        var noOu = await directory.ImportHosts(Import("ipc-x", "02:00:00:00:00:51", "HMD-X", ""));
        Assert.Equal(400, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(noOu).StatusCode);
        // Host names and addresses follow the registration rules.
        Assert.Equal(400, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(await directory.ImportHosts(Import("*", "02:00:00:00:00:52", "HMD-W", ou))).StatusCode);
        Assert.Equal(400, Assert.IsAssignableFrom<Microsoft.AspNetCore.Mvc.ObjectResult>(await directory.ImportHosts(Import("ipc-y", "02:00:00:00:00:53", "HMD-Y", ou, "10.0.0.1\r\nfull address:s:evil"))).StatusCode);
        await using (var check = factory.CreateDbContext())
        {
            Assert.Empty(await check.ClientPcs.IgnoreQueryFilters().ToListAsync());
        }

        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await directory.ImportHosts(Import("ipc-x", "02:00:00:00:00:51", "HMD-X", ou)));
        await using (var check = factory.CreateDbContext())
        {
            var imported = await check.ClientPcs.IgnoreQueryFilters().SingleAsync(p => p.MachineIdentifier == "HMD-X");
            Assert.Null(imported.LastOnline);
            Assert.Equal("org-a", Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(imported.SystemMetadata));
        }

        // The device reports: adopted without an organisation, the claim waits for a system administrator.
        await using (var ingest = factory.CreateDbContext())
        {
            var report = await new ControllerRepository(ingest).UpsertReportedDeviceAsync(new ClientPc
            {
                MacAddress = "02:00:00:00:00:51",
                Hostname = "ipc-x",
                MachineIdentifier = "HMD-X",
                LastOnline = Now
            });
            Assert.False(report.Rejected);
            Assert.Null(report.ClientPc.OrganizationId);
            Assert.Equal("org-a", report.PendingOrganizationClaim);
        }
    }

    [Theory]
    [InlineData("plc")]
    [InlineData("event")]
    [InlineData("lifecycle")]
    public async Task APreRegisteredDevice_IsAdoptedWithoutTheClaimantsOrganisation_ByItsFirstMessageOfAnyKind(string first)
    {
        // Security review r10 A3-5: a PLC block before the first system report set LastOnline, so the claim rule (which
        // ran only while LastOnline was null) never stripped the claimant's organisation.
        var factory = TestSupport.NewFactory("claim-first-message-" + first);
        await using (var tenant = factory.CreateDbContext())
        {
            tenant.CurrentOrganizationId = "org-a";
            Assert.IsType<Microsoft.AspNetCore.Mvc.CreatedAtActionResult>((await Registrar(tenant, "org-a").CreateClientPc(
                new ClientPc { Name = "claimed", MacAddress = "02:00:00:00:00:61", MachineIdentifier = "HMD-FIRST" })).Result);
        }

        await using (var db = factory.CreateDbContext())
        {
            var ingestion = Ingestion(factory, db);
            switch (first)
            {
                case "plc":
                    Assert.True(await ingestion.ProcessPlcMemoryAsync("HMD-FIRST", new Heimdall.Shared.Protos.Telemetry.AdsPlcMemoryBlock { SymbolName = "MAIN.nCounter", StructuredValue = new Heimdall.Shared.Protos.Telemetry.TelemetryValue { Int32Value = 1 } }));
                    break;
                case "event":
                    Assert.True(await ingestion.ProcessAgentEventAsync(new AgentEventMessage { MachineIdentifier = "HMD-FIRST", Source = "Agent", Level = "Information", Message = "hello" }));
                    break;
                default:
                    await ingestion.ProcessAgentEventAsync(new AgentEventMessage
                    {
                        MachineIdentifier = "HMD-FIRST",
                        Source = AgentLifecycleIngestor.Source,
                        Level = "Information",
                        EventId = Guid.NewGuid().ToString(),
                        PayloadJson = "{\"schema\":\"heimdall.lifecycle/1\",\"phase\":\"online\",\"sessionId\":\"s-1\"}",
                        Timestamp = Timestamp.FromDateTimeOffset(Now)
                    });
                    break;
            }
        }

        await using (var check = factory.CreateDbContext())
        {
            var pc = await check.ClientPcs.IgnoreQueryFilters().SingleAsync(p => p.MachineIdentifier == "HMD-FIRST");
            Assert.Null(pc.OrganizationId);
            Assert.Equal("org-a", Heimdall.Contracts.Inventory.ComponentLinkResolver.OrganizationClaim(pc.SystemMetadata));
            // Rows the message left behind are not the claimant's either.
            Assert.DoesNotContain(await check.AgentEvents.IgnoreQueryFilters().ToListAsync(), e => e.OrganizationId == "org-a");
        }

        // The system report that follows keeps it that way.
        await using (var ingest = factory.CreateDbContext())
        {
            var report = await new ControllerRepository(ingest).UpsertReportedDeviceAsync(new ClientPc
            {
                MacAddress = "02:00:00:00:00:61",
                Hostname = "ipc-first",
                MachineIdentifier = "HMD-FIRST",
                LastOnline = Now.AddMinutes(1)
            });
            Assert.Null(report.ClientPc.OrganizationId);
        }
    }

    [Fact]
    public async Task AnAgentReportedHostName_ThatIsNoHostName_IsNotStored()
    {
        // Security review r10 A3-2: host names enter through agent reports too; "*" would be certified by the first-label rule.
        var factory = TestSupport.NewFactory("reported-hostname");
        await using (var db = factory.CreateDbContext())
        {
            Assert.True((await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest { Hostname = "*", MachineIdentifier = "HMD-STAR", MacAddress = "02:00:00:00:00:71" })).Success);
            Assert.True((await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest { Hostname = "ipc-01", MachineIdentifier = "HMD-OK", MacAddress = "02:00:00:00:00:72" })).Success);
        }
        await using var check = factory.CreateDbContext();
        Assert.Null((await check.ClientPcs.IgnoreQueryFilters().SingleAsync(p => p.MachineIdentifier == "HMD-STAR")).Hostname);
        Assert.Equal("ipc-01", (await check.ClientPcs.IgnoreQueryFilters().SingleAsync(p => p.MachineIdentifier == "HMD-OK")).Hostname);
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
