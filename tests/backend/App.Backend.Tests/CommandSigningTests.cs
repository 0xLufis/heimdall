using System;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using App.Agent.Daemon;
using App.Backend.Api.Controllers.V1;
using App.Infrastructure.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Every queued agent command is signed by the backend with the one <see cref="ICommandSigner"/> key,
/// in the format the agent verifies (RSA-SHA256 PKCS#1 over the UTF-8 payload).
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

    [Fact]
    public async Task FileCheck_IsQueuedSigned_AndVerifiesOnTheAgent()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);
        var pcId = Guid.NewGuid();

        var result = await controller.FileCheck(pcId, "C:\\Recipes\\line1.csv");
        Assert.IsType<OkObjectResult>(result);

        await using var db = factory.CreateDbContext();
        var command = await db.QueuedAgentCommands.SingleAsync();
        Assert.Equal("FILE_CHECK", command.Type);
        Assert.False(string.IsNullOrEmpty(command.Signature));
        Assert.True(AgentTrusting(DevSigner).VerifySignature(command.Payload, command.Signature));
    }

    [Fact]
    public async Task UpdateConfig_IsSignedByTheServer_NotByTheCaller()
    {
        var factory = NewFactory();
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, DevSigner);

        var result = await controller.UpdateConfig(Guid.NewGuid(), new AgentConfigUpdateDto { Config = new { BackendUrl = "http://backend:5001" } });
        Assert.IsType<OkObjectResult>(result);

        await using var db = factory.CreateDbContext();
        var command = await db.QueuedAgentCommands.SingleAsync();
        Assert.Equal("UPDATE_CONFIG", command.Type);
        Assert.True(AgentTrusting(DevSigner).VerifySignature(command.Payload, command.Signature));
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
    public async Task MasterPolicy_IsSignedForEveryAgent()
    {
        var factory = NewFactory();
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-1", MacAddress = "00:00:00:00:00:01" });
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-2", MacAddress = "00:00:00:00:00:02" });
            await seed.SaveChangesAsync();
        }
        var controller = new SystemSettingsController(factory, NullLogger<SystemSettingsController>.Instance, commandSigner: DevSigner);

        Assert.IsType<OkObjectResult>(await controller.PushAgentMasterPolicy(new PushMasterPolicyDto { PolicyJson = "{\"AllowRemoteExecution\":false}" }));

        await using var db = factory.CreateDbContext();
        var commands = await db.QueuedAgentCommands.ToListAsync();
        Assert.Equal(2, commands.Count);
        var agent = AgentTrusting(DevSigner);
        Assert.All(commands, c => Assert.True(agent.VerifySignature(c.Payload, c.Signature)));
    }

    [Fact]
    public async Task DiagnosticSnapshotTrigger_IsSignedWhenASignerIsAvailable()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("snapshot-sign-" + Guid.NewGuid().ToString("N")).Options;
        await using var db = new AppDbContext(options);
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "ipc-1", MacAddress = "00:00:00:00:00:03" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();

        var repo = new App.Infrastructure.Repositories.ControllerRepository(db, DevSigner);
        await repo.CreateDiagnosticSnapshotAsync(pc.Id, "user-1", "User One", null);

        var command = db.QueuedAgentCommands.Single(c => c.Type == "TRIGGER_DIAGNOSTIC_SNAPSHOT");
        Assert.True(AgentTrusting(DevSigner).VerifySignature(command.Payload, command.Signature));
    }
}
