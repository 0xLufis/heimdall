using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Collections.Generic;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.CommandHandling;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Every queued agent command is signed by the backend with the one <see cref="ICommandSigner"/> key over
/// its envelope (type, target machine, payload, validity, nonce), which the agent's
/// <see cref="CommandAuthenticator"/> verifies; the legacy payload-only signature is emitted alongside
/// during the compatibility window.
/// </summary>
public class CommandSigningTests
{
    private static readonly CommandSigner DevSigner = new(privateKeyPem: null, allowTemporaryKey: true);

    private static TestDbContextFactory NewFactory() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase("command-signing-" + Guid.NewGuid().ToString("N")).Options);

    /// <summary>The agent's own verification code, configured with the backend's public key.</summary>
    private static ConfigurationService AgentTrusting(ICommandSigner signer) => new(
        NullLogger<ConfigurationService>.Instance,
        new AgentConfig { ServerPublicKey = signer.PublicKeyPem, AllowUnsignedCommands = false });

    [Fact]
    public void Signer_WithoutKey_RefusesOutsideDevelopmentAndTest()
    {
        Assert.True(CommandSigner.AllowsTemporaryKey("Development"));
        Assert.True(CommandSigner.AllowsTemporaryKey("Test"));
        Assert.False(CommandSigner.AllowsTemporaryKey("Production"));
        Assert.False(CommandSigner.AllowsTemporaryKey("Staging"));

        using var production = new CommandSigner(privateKeyPem: null, allowTemporaryKey: false);
        Assert.False(production.CanSign);
        Assert.Throws<SigningKeyUnavailableException>(() => production.SignPayload("x"));
    }

    [Fact]
    public async Task Signer_WithAPublicKeyOnly_CannotSign_SoCommandsAnswer503()
    {
        using var rsa = RSA.Create(2048);
        // The agents' ServerPublicKey pasted into HEIMDALL_MASTER_PRIVATE_KEY: imports without error, cannot sign.
        foreach (var publicPem in new[] { rsa.ExportSubjectPublicKeyInfoPem(), rsa.ExportRSAPublicKeyPem() })
        {
            using var production = new CommandSigner(publicPem, allowTemporaryKey: false);
            Assert.True(production.IsTemporaryKey);
            Assert.False(production.CanSign);
            Assert.Throws<SigningKeyUnavailableException>(() => production.SignPayload("x"));

            var factory = NewFactory();
            var pcId = await SeedPcAsync(factory);
            var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, production);
            Assert.Equal(StatusCodes.Status503ServiceUnavailable,
                Assert.IsType<ObjectResult>(await controller.FileCheck(pcId, "C:\\Recipes\\line1.csv")).StatusCode);

            // Development keeps working with a temporary key, as without any key.
            using var development = new CommandSigner(publicPem, allowTemporaryKey: true);
            Assert.True(development.CanSign);
            Assert.True(development.VerifyData(System.Text.Encoding.UTF8.GetBytes("x"), Convert.FromBase64String(development.SignPayload("x"))));
        }
    }

    [Fact]
    public void Signer_WithConfiguredKey_SignsEverywhere_AndTheAgentVerifies()
    {
        using var rsa = RSA.Create(2048);
        using var signer = new CommandSigner(rsa.ExportRSAPrivateKeyPem(), allowTemporaryKey: false);
        Assert.False(signer.IsTemporaryKey);
        Assert.True(signer.CanSign);

        var agent = AgentTrusting(signer);
        string signature = signer.SignPayload("{\"a\":1}");
        Assert.True(agent.VerifySignature("{\"a\":1}", signature));
        Assert.False(agent.VerifySignature("{\"a\":2}", signature));
    }

    private const string MachineId = "HMD-MACHINE-1";

    // PCs of an organisation: one without needs a system administrator for every command (OrganizationlessClientPcControlTests).
    private static async Task<Guid> SeedPcAsync(TestDbContextFactory factory, string? machineIdentifier = MachineId, string? organizationId = "org-t")
    {
        var id = Guid.NewGuid();
        await using var db = factory.CreateDbContext();
        db.ClientPcs.Add(new ClientPc { Id = id, Hostname = "ipc-" + id.ToString("N")[..6], MacAddress = "00:00:00:00:00:09", MachineIdentifier = machineIdentifier, OrganizationId = organizationId });
        await db.SaveChangesAsync();
        return id;
    }

    /// <summary>The agent's command authentication for the machine <paramref name="machineIdentifier"/>.</summary>
    internal static CommandAuthenticator AgentAuthenticator(ICommandSigner signer, string machineIdentifier = MachineId,
        AgentConfig? config = null, TimeProvider? clock = null) =>
        new(new ConfigurationService(NullLogger<ConfigurationService>.Instance,
                config ?? new AgentConfig { ServerPublicKey = signer.PublicKeyPem, AllowUnsignedCommands = false }),
            new FixedIdentity(machineIdentifier), new CommandReplayGuard(), clock);

    internal sealed class FixedIdentity(string machineIdentifier) : IMachineIdentity
    {
        public string MachineIdentifier => machineIdentifier;
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<NetworkAdapterInfo>? adapters = null) => "00:00:00:00:00:09";
    }

    [Fact]
    public async Task FileCheck_IsQueuedSigned_AndVerifiesOnTheAgent()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);
        var pcId = await SeedPcAsync(factory);

        var result = await controller.FileCheck(pcId, "C:\\Recipes\\line1.csv");
        Assert.IsType<OkObjectResult>(result);

        await using var db = factory.CreateDbContext();
        var command = await db.QueuedAgentCommands.SingleAsync();
        Assert.Equal("FILE_CHECK", command.Type);
        // The agent's path, as written: not resolved with the backend's rules ("/app/C:\Recipes\line1.csv" on Linux).
        Assert.Equal("C:\\Recipes\\line1.csv", command.Payload);
        Assert.Equal(MachineId, command.TargetMachineIdentifier);
        Assert.False(string.IsNullOrEmpty(command.EnvelopeSignature));
        Assert.True(AgentAuthenticator(DevSigner).Authenticate(TelemetryIngestionService.ToServerCommand(command)).Accepted);
    }

    [Fact]
    public async Task FileCheck_ValidatesTheSyntaxOnly_AndQueuesThePathAsGiven()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);
        var pcId = await SeedPcAsync(factory);

        foreach (var path in new[] { " \\\\server\\share\\x.nc ", "D:\\CNC\\prog1.nc", "recipes/part.nc", "/opt/recipes/line 1.csv" })
        {
            Assert.IsType<OkObjectResult>(await controller.FileCheck(pcId, path));
        }
        foreach (var path in new[] { "C:\\Recipes\\..\\Windows\\win.ini", "../etc/passwd", "C:\\x\u0001y", "C:\\x\\run.ps1", "file:///etc/passwd",
                     "C:\\x\\CON.txt", "C:\\" + new string('a', Heimdall.Contracts.Sanitization.PathSanitizer.MaxPathLength) })
        {
            Assert.IsType<BadRequestObjectResult>(await controller.FileCheck(pcId, path));
        }

        await using var db = factory.CreateDbContext();
        Assert.Equal(new[] { "/opt/recipes/line 1.csv", "D:\\CNC\\prog1.nc", "\\\\server\\share\\x.nc", "recipes/part.nc" },
            (await db.QueuedAgentCommands.Select(c => c.Payload).ToListAsync()).OrderBy(p => p, StringComparer.Ordinal));
    }

    [Fact]
    public async Task PluginControl_IsQueuedSigned_WithANormalizedPayload_AndBadRequestsAreRefused()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);
        var pcId = await SeedPcAsync(factory);

        var result = await controller.PluginControl(pcId, new Heimdall.Contracts.Plugins.PluginControlRequest
        {
            PluginId = "heimdall.kiosk-browser",
            Operation = "ACTION",
            ActionName = "reload"
        });
        Assert.IsType<OkObjectResult>(result);

        await using (var db = factory.CreateDbContext())
        {
            var command = await db.QueuedAgentCommands.SingleAsync();
            Assert.Equal("PLUGIN_CONTROL", command.Type);
            var payload = System.Text.Json.JsonSerializer.Deserialize<Heimdall.Contracts.Plugins.PluginControlRequest>(command.Payload,
                new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
            Assert.Equal("heimdall.kiosk-browser", payload.PluginId);
            Assert.Equal("action", payload.Operation);
            Assert.Equal("reload", payload.ActionName);
            Assert.True(AgentAuthenticator(DevSigner).Authenticate(TelemetryIngestionService.ToServerCommand(command)).Accepted);
        }

        Assert.IsType<BadRequestObjectResult>(await controller.PluginControl(pcId, new Heimdall.Contracts.Plugins.PluginControlRequest { PluginId = "x", Operation = "format" }));
        Assert.IsType<BadRequestObjectResult>(await controller.PluginControl(pcId, new Heimdall.Contracts.Plugins.PluginControlRequest { PluginId = "x", Operation = "action" }));
        Assert.IsType<BadRequestObjectResult>(await controller.PluginControl(pcId, null));
    }

    [Fact]
    public async Task UpdateConfig_IsSignedByTheServer_NotByTheCaller()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);
        var pcId = await SeedPcAsync(factory);

        var result = await controller.UpdateConfig(pcId, new AgentConfigUpdateDto { Config = new { HeartbeatIntervalSeconds = 30 } });
        Assert.IsType<OkObjectResult>(result);

        await using var db = factory.CreateDbContext();
        var command = await db.QueuedAgentCommands.SingleAsync();
        Assert.Equal("UPDATE_CONFIG", command.Type);
        Assert.True(AgentAuthenticator(DevSigner).Authenticate(TelemetryIngestionService.ToServerCommand(command)).Accepted);
        // Legacy payload-only signature during the compatibility window.
        Assert.True(AgentTrusting(DevSigner).VerifySignature(command.Payload, command.Signature));
    }

    [Fact]
    public async Task UpdateConfig_LetsEndpointManagersChangeOperationalSettingsOnly_AnchorsNeedSystemAdministration()
    {
        var factory = NewFactory();
        var pcId = await SeedPcAsync(factory, organizationId: "org-a");
        var pki = new Heimdall.Backend.Api.Services.Pki.PkiService(factory, NullLogger<Heimdall.Backend.Api.Services.Pki.PkiService>.Instance);
        await pki.CreateSelfSignedRootAsync("admin@test");
        var bundle = await pki.GetTrustBundlePemAsync();
        AgentCommandController As(string role, string? organization = null) => new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner,
            MachineGroupWriteScopeTests.BuildAuthorization(), pki).As(TestSupport.Caller(organization, "u-" + role, role));
        var plantDirector = As(Heimdall.Contracts.Security.HeimdallRoles.PlantDirector);
        var engineer = As(Heimdall.Contracts.Security.HeimdallRoles.Engineer, "org-a");

        // The takeover of the finding: a new backend, server key and CA, in any spelling of the keys.
        foreach (var config in new object[]
        {
            new { BackendUrl = "http://rogue:5001" },
            new { serverPublicKey = "-----BEGIN PUBLIC KEY-----" },
            new { TrustedCaCertificatesPem = "-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----" },
            new { MqttUseTls = false }, new { AuthType = "NoAuth" }, new { AllowedPluginCapabilities = new[] { "*" } },
            new { PluginsDirectory = "/tmp" }, new { ExtensionApiKey = "k" }, new { Environment = "Development" },
            new { HeartbeatIntervalSeconds = 5, UnknownSetting = 1 },
            // The old command dialog's sampling interval: not an agent setting, no longer allowed for endpoint managers.
            new { SamplingIntervalSeconds = 30 },
        })
        {
            var refused = Assert.IsType<ObjectResult>(await plantDirector.UpdateConfig(pcId, new AgentConfigUpdateDto { Config = config }));
            Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        }
        // Not an object: refused before anything else.
        Assert.IsType<BadRequestObjectResult>(await engineer.UpdateConfig(pcId, new AgentConfigUpdateDto { Config = new[] { 1, 2 } }));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(db.QueuedAgentCommands);
        }

        // Operational settings, and the backend's own trust bundle (the command dialog's "Load Heimdall bundle").
        Assert.IsType<OkObjectResult>(await engineer.UpdateConfig(pcId, new AgentConfigUpdateDto
        {
            Config = new { heartbeatIntervalSeconds = 30, RecipeWatchDirectories = new[] { "recipes" } }
        }));
        Assert.IsType<OkObjectResult>(await engineer.UpdateConfig(pcId, new AgentConfigUpdateDto
        {
            Config = new Dictionary<string, object> { [Heimdall.Backend.Api.Services.AgentConfigUpdatePolicy.TrustBundleKey] = bundle.Replace("\n", "\r\n") + "\n" }
        }));
        // A system administrator may change an anchor.
        Assert.IsType<OkObjectResult>(await As(Heimdall.Contracts.Security.HeimdallRoles.SystemAdmin).UpdateConfig(pcId,
            new AgentConfigUpdateDto { Config = new { BackendUrl = "https://heimdall.example:5001" } }));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(3, await db.QueuedAgentCommands.CountAsync());
        }
    }

    [Fact]
    public void UpdateConfigOperationalKeys_AreAgentSettings_AndExcludeEveryTrustAnchor()
    {
        var agentSettings = typeof(Heimdall.Agent.Daemon.AgentConfig).GetProperties().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Every operational key is a real agent setting (the old dialog's SamplingIntervalSeconds is not one, and not allowed).
        Assert.All(Heimdall.Backend.Api.Services.AgentConfigUpdatePolicy.OperationalKeys, key => Assert.Contains(key, agentSettings));
        Assert.DoesNotContain("SamplingIntervalSeconds", Heimdall.Backend.Api.Services.AgentConfigUpdatePolicy.OperationalKeys);
        foreach (var anchor in new[]
        {
            "BackendUrl", "AuthType", "ClientCertificatePath", "ClientCertificatePassword", "ClientCertificateKeyPath", "ClientCertificateThumbprint",
            "ServerPublicKey", "TrustedCaCertificatesPem", "MqttUseTls",
            "AllowUnsignedCommands", "AllowLegacyCommandSignatures", "AllowUnsignedPlugins", "AllowUnconfinedPlugins", "AllowedPluginCapabilities",
            "Environment", "ExtensionApiKey", "PluginsDirectory", "SandboxesDirectory", "RequireLoopbackForExtensions",
            "EnforceHardwareBinding", "SpoolEncryptionMode", "TelemetryPayloadEncryption", "AllowRemoteExecution"
        })
        {
            Assert.Contains(anchor, agentSettings);
            Assert.DoesNotContain(anchor, Heimdall.Backend.Api.Services.AgentConfigUpdatePolicy.OperationalKeys);
        }
    }

    [Fact]
    public async Task Commands_ForUnknownPcsOrPcsWithoutIdentifier_AreNotQueued()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);
        Assert.IsType<NotFoundObjectResult>(await controller.FileCheck(Guid.NewGuid(), "C:\\Recipes\\line1.csv"));
        var anonymousPc = await SeedPcAsync(factory, machineIdentifier: null);
        Assert.IsType<ConflictObjectResult>(await controller.FileCheck(anonymousPc, "C:\\Recipes\\line1.csv"));
        await using var db = factory.CreateDbContext();
        Assert.Empty(db.QueuedAgentCommands);
    }

    [Fact]
    public async Task Commands_ForAnotherOrganizationsPc_AreNotQueued()
    {
        var factory = NewFactory();
        var pcId = await SeedPcAsync(factory, organizationId: "org-b");
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner,
            MachineGroupWriteScopeTests.BuildAuthorization()).As(TestSupport.Caller("org-a", "u-eng", Heimdall.Contracts.Security.HeimdallRoles.Engineer));
        Assert.IsType<NotFoundObjectResult>(await controller.FileCheck(pcId, "C:\\Recipes\\line1.csv"));
    }

    [Fact]
    public async Task Commands_WithoutSigningKey_Answer503_AndQueueNothing()
    {
        var factory = NewFactory();
        using var production = new CommandSigner(privateKeyPem: null, allowTemporaryKey: false);
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, production);

        var fileCheck = Assert.IsType<ObjectResult>(await controller.FileCheck(Guid.NewGuid(), "C:\\Recipes\\line1.csv"));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, fileCheck.StatusCode);
        var update = Assert.IsType<ObjectResult>(await controller.UpdateConfig(Guid.NewGuid(), new AgentConfigUpdateDto { Config = new { } }));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, update.StatusCode);

        await using var db = factory.CreateDbContext();
        Assert.Empty(db.QueuedAgentCommands);
    }

    [Fact]
    public async Task MasterPolicy_IsScopedToTheCallersOrganization_UnlessAllOrganizationsIsExplicit()
    {
        var factory = NewFactory();
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-a1", MacAddress = "00:00:00:00:00:01", MachineIdentifier = "M-A1", OrganizationId = "org-a" });
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-a2", MacAddress = "00:00:00:00:00:02", MachineIdentifier = null, OrganizationId = "org-a" });
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-b1", MacAddress = "00:00:00:00:00:03", MachineIdentifier = "M-B1", OrganizationId = "org-b" });
            await seed.SaveChangesAsync();
        }
        SystemSettingsController Controller(string? org) =>
            new SystemSettingsController(factory, NullLogger<SystemSettingsController>.Instance, commandSigner: DevSigner)
                .As(TestSupport.Caller(org, "u-admin", Heimdall.Contracts.Security.HeimdallRoles.SystemAdmin));
        var policy = "{\"AllowRemoteExecution\":false}";

        // No target at all: refused instead of reaching every tenant.
        Assert.IsType<BadRequestObjectResult>(await Controller(null).PushAgentMasterPolicy(new PushMasterPolicyDto { PolicyJson = policy }));

        Assert.IsType<OkObjectResult>(await Controller("org-a").PushAgentMasterPolicy(new PushMasterPolicyDto { PolicyJson = policy }));
        await using (var db = factory.CreateDbContext())
        {
            var command = await db.QueuedAgentCommands.SingleAsync();
            Assert.Equal("M-A1", command.TargetMachineIdentifier);
            Assert.True(AgentAuthenticator(DevSigner, "M-A1").Authenticate(TelemetryIngestionService.ToServerCommand(command)).Accepted);
            // The same signed command does not execute on another machine.
            Assert.False(AgentAuthenticator(DevSigner, "M-B1").Authenticate(TelemetryIngestionService.ToServerCommand(command)).Accepted);
        }

        Assert.IsType<OkObjectResult>(await Controller(null).PushAgentMasterPolicy(new PushMasterPolicyDto { PolicyJson = policy, AllOrganizations = true }));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(3, await db.QueuedAgentCommands.CountAsync());
            Assert.Contains(await db.QueuedAgentCommands.ToListAsync(), c => c.TargetMachineIdentifier == "M-B1");
        }
    }

    [Fact]
    public async Task DiagnosticSnapshotTrigger_IsSignedWhenASignerIsAvailable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("snapshot-sign-" + Guid.NewGuid().ToString("N")).Options;
        await using var db = new AppDbContext(options);
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-1", MacAddress = "00:00:00:00:00:03", MachineIdentifier = MachineId };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        var repo = new Heimdall.Infrastructure.Repositories.ControllerRepository(db, DevSigner);
        await repo.CreateDiagnosticSnapshotAsync(pc.Id, "user-1", "User One", null);

        var command = db.QueuedAgentCommands.Single(c => c.Type == "TRIGGER_DIAGNOSTIC_SNAPSHOT");
        Assert.True(AgentAuthenticator(DevSigner).Authenticate(TelemetryIngestionService.ToServerCommand(command)).Accepted);
    }
}
