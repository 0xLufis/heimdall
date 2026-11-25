using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Backend.Api.Services.Plugins;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// A plugin push can be followed: the answer of <c>POST api/v1/plugin/{id}/push/agent/{clientPcId}</c> names the
/// queued command, the command records who queued it, and the command list names the plugin and its version.
/// </summary>
public class PluginPushTraceabilityTests
{
    private static PluginManifest Manifest() => new() { PluginId = "spindle-vibration-monitor", Name = "Spindle monitor", Version = "1.2.0", Entrypoint = "main.py" };

    private static PluginController Controller(PluginService service) => new(service)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = TestSupport.Caller(null, "u-eng", HeimdallRoles.ItAdmin) } }
    };

    [Fact]
    public async Task PushToAgent_AnswersTheCommandId_RecordsTheActor_AndTheListNamesThePlugin()
    {
        var factory = TestSupport.NewFactory("plugin-push-trace");
        await using var db = factory.CreateDbContext();
        var pc = new ClientPc { Id = Guid.NewGuid(), Name = "ipc", Hostname = "ipc-1", MacAddress = "02:00:00:00:00:21", MachineIdentifier = "HMD-PUSH-1", OrganizationId = "org-a" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();
        var service = new PluginService(db, NullLogger<PluginService>.Instance);
        await service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "print('secret-body')" });

        var result = Assert.IsType<OkObjectResult>(await Controller(service).PushToAgent("spindle-vibration-monitor", pc.Id));

        using var body = JsonDocument.Parse(JsonSerializer.Serialize(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        Assert.Equal(new[] { "commandId", "message" }, body.RootElement.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        Assert.Equal($"Plugin 'spindle-vibration-monitor' queued for deployment to agent {pc.Id}.", body.RootElement.GetProperty("message").GetString());
        var command = await db.QueuedAgentCommands.AsNoTracking().SingleAsync();
        Assert.Equal(command.Id, body.RootElement.GetProperty("commandId").GetGuid());
        Assert.Equal("INSTALL_PLUGIN", command.Type);
        Assert.Equal(AgentCommandSummaries.Actor(TestSupport.Caller(null, "u-eng", HeimdallRoles.ItAdmin)), command.CreatedBy);
        Assert.False(string.IsNullOrEmpty(command.CreatedBy));

        // The list item: the plugin and its version from the bundle's manifest, nothing else of the payload.
        var item = AgentCommandSummaries.ToListItem(command, DateTimeOffset.UtcNow);
        Assert.Equal("Install plugin spindle-vibration-monitor 1.2.0", item.Summary);
        Assert.Equal(command.CreatedBy, item.CreatedBy);
        Assert.DoesNotContain("secret-body", JsonSerializer.Serialize(item));
    }

    [Fact]
    public async Task PushToAgent_UnknownPluginOrClientPc_Is404_WithoutACommand()
    {
        var factory = TestSupport.NewFactory("plugin-push-trace-404");
        await using var db = factory.CreateDbContext();
        var service = new PluginService(db, NullLogger<PluginService>.Instance);
        await service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "1" });

        Assert.IsType<NotFoundObjectResult>(await Controller(service).PushToAgent("spindle-vibration-monitor", Guid.NewGuid()));
        Assert.IsType<NotFoundObjectResult>(await Controller(service).PushToAgent("unknown", Guid.NewGuid()));
        Assert.Empty(db.QueuedAgentCommands);
    }

    [Fact]
    public async Task PushToMachine_AnswersOneCommandIdPerTargetedClientPc()
    {
        var factory = TestSupport.NewFactory("plugin-push-trace-machine");
        await using var db = factory.CreateDbContext();
        var reachable = new ClientPc { Id = Guid.NewGuid(), Name = "a", Hostname = "a", MacAddress = "02:00:00:00:00:31", MachineIdentifier = "HMD-M-1", OrganizationId = "org-a" };
        var silent = new ClientPc { Id = Guid.NewGuid(), Name = "b", Hostname = "b", MacAddress = "02:00:00:00:00:32", MachineIdentifier = "", OrganizationId = "org-a" };
        var machine = new Machine { Id = Guid.NewGuid(), Name = "ST-1", Controllers = { reachable, silent } };
        db.Machines.Add(machine);
        await db.SaveChangesAsync();
        var service = new PluginService(db, NullLogger<PluginService>.Instance);
        await service.RegisterAndSignPluginAsync(Manifest(), new Dictionary<string, string> { ["main.py"] = "1" });

        var result = Assert.IsType<OkObjectResult>(await Controller(service).PushToMachine("spindle-vibration-monitor", machine.Id));

        using var body = JsonDocument.Parse(JsonSerializer.Serialize(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var command = await db.QueuedAgentCommands.AsNoTracking().SingleAsync();
        Assert.Equal(reachable.Id, command.ClientPcId);
        Assert.Equal(new[] { command.Id }, body.RootElement.GetProperty("commandIds").EnumerateArray().Select(e => e.GetGuid()));
        Assert.False(string.IsNullOrEmpty(command.CreatedBy));
        Assert.IsType<NotFoundObjectResult>(await Controller(service).PushToMachine("spindle-vibration-monitor", Guid.NewGuid()));
    }

    [Fact]
    public void Summary_ReadsThePluginFromABundleManifest_OrFromFlatFields()
    {
        static string Of(string type, string payload) => AgentCommandSummaries.Summarize(new QueuedAgentCommand { Type = type, Payload = payload });
        Assert.Equal("Install plugin p1 2.0.0", Of("INSTALL_PLUGIN", "{\"Manifest\":{\"PluginId\":\"p1\",\"Version\":\"2.0.0\",\"Signature\":\"c2ln\"},\"Files\":{\"main.py\":\"x\"}}"));
        Assert.Equal("Install plugin p1", Of("INSTALL_PLUGIN", "{\"manifest\":{\"pluginId\":\"p1\"}}"));
        Assert.Equal("Install plugin p1 2.0.0", Of("INSTALL_PLUGIN", "{\"pluginId\":\"p1\",\"version\":\"2.0.0\"}"));
        Assert.Equal("Install a plugin", Of("INSTALL_PLUGIN", "{\"Manifest\":{}}"));
        Assert.Equal("Install a plugin", Of("INSTALL_PLUGIN", "{\"Manifest\":\"p1\"}"));
    }

    [Fact]
    public async Task TrustBundlePush_RecordsTheActorOnItsCommands()
    {
        var factory = TestSupport.NewFactory("trust-bundle-actor");
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Hostname = "A1", MacAddress = "02:00:00:00:00:A1", MachineIdentifier = "m-a1" });
            await seed.SaveChangesAsync();
        }
        using var signer = new CommandSigner(privateKeyPem: null, allowTemporaryKey: true);
        var pki = new PkiService(factory, NullLogger<PkiService>.Instance);
        await pki.CreateSelfSignedRootAsync(null);
        var distributor = new TrustBundleDistributor(factory, pki, NullLogger<TrustBundleDistributor>.Instance, signer);

        await distributor.QueueAsync(null, allOrganizations: true, "u-it");

        await using var db = factory.CreateDbContext();
        Assert.Equal("u-it", (await db.QueuedAgentCommands.SingleAsync()).CreatedBy);
    }
}
