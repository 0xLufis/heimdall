using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// <c>GET api/v1/AgentCommand/{clientPcId}</c>: a client PC's queued and past commands, newest first, with a
/// status word (queued / delivered / failed) and a description built from non-secret fields. Payloads and
/// signatures never appear in the answer.
/// </summary>
public class AgentCommandListTests
{
    private const string MachineId = "HMD-LIST-1";
    private const string Secret = "kiosk-token-s3cr3t-9f4b1c";
    private static readonly CommandSigner DevSigner = new(privateKeyPem: null, allowTemporaryKey: true);

    private static AgentCommandController Controller(TestDbContextFactory factory, IAuthorizationService? authorization = null) =>
        new(factory, NullLogger<AgentCommandController>.Instance, DevSigner, authorization);

    private static async Task<Guid> SeedPcAsync(TestDbContextFactory factory, string? organizationId = null)
    {
        var id = Guid.NewGuid();
        await using var db = factory.CreateDbContext();
        db.ClientPcs.Add(new ClientPc { Id = id, Name = "ipc", Hostname = "ipc-" + id.ToString("N")[..6], MacAddress = "00:00:00:00:00:09", MachineIdentifier = MachineId, OrganizationId = organizationId });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task<Guid> SeedCommandAsync(TestDbContextFactory factory, Guid pc, string type, string payload, DateTimeOffset createdAt,
        string? organizationId = null, Action<QueuedAgentCommand>? edit = null)
    {
        var command = DevSigner.Sign(new QueuedAgentCommand { Id = Guid.NewGuid(), ClientPcId = pc, OrganizationId = organizationId, Type = type, Payload = payload, CreatedAt = createdAt }, MachineId);
        edit?.Invoke(command);
        await using var db = factory.CreateDbContext();
        db.QueuedAgentCommands.Add(command);
        await db.SaveChangesAsync();
        return command.Id;
    }

    private static List<AgentCommandListItemDto> Items(IActionResult result) =>
        Assert.IsType<AgentCommandListDto>(Assert.IsType<OkObjectResult>(result).Value).Items;

    private static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void List_RequiresThePolicyOfQueuingAConfigurationCommand()
    {
        static string? Policy(string method) => typeof(AgentCommandController).GetMethod(method)!.GetCustomAttribute<AuthorizeAttribute>()?.Policy;
        Assert.Equal(AuthorizationPolicies.EndpointConfigManagement, Policy(nameof(AgentCommandController.List)));
        Assert.Equal(Policy(nameof(AgentCommandController.UpdateConfig)), Policy(nameof(AgentCommandController.List)));
        Assert.Equal(Policy(nameof(AgentCommandController.PluginControl)), Policy(nameof(AgentCommandController.List)));
    }

    [Fact]
    public async Task List_MapsTheQueueStatesToStatusWords_NewestFirst_AndFiltersByStatus()
    {
        var factory = TestSupport.NewFactory("command-list");
        var pc = await SeedPcAsync(factory);
        var now = DateTimeOffset.UtcNow;
        var deliveredAt = now.AddMinutes(-39);
        var delivered = await SeedCommandAsync(factory, pc, "FILE_CHECK", "C:\\Recipes\\line1.csv", now.AddMinutes(-40),
            edit: c => { c.IsProcessed = true; c.DeliveredAt = deliveredAt; c.CreatedBy = "Eva Engineer"; });
        var dropped = await SeedCommandAsync(factory, pc, "UPDATE_CONFIG", "{\"a\":1,\"b\":2}", now.AddMinutes(-30),
            edit: c => { c.IsProcessed = true; c.Result = QueuedAgentCommand.ExpiredResult; });
        var legacy = await SeedCommandAsync(factory, pc, "TRIGGER_DIAGNOSTIC_SNAPSHOT", "{\"SnapshotId\":\"x\"}", now.AddMinutes(-20),
            edit: c => c.IsProcessed = true); // a row from before delivery times were stored
        var overdue = await SeedCommandAsync(factory, pc, "SET_MASTER_POLICY", "{}", now.AddMinutes(-10),
            edit: c => c.ExpiresAt = now.AddMinutes(-1)); // never fetched, already expired
        var queued = await SeedCommandAsync(factory, pc, "PLUGIN_CONTROL", Json(new PluginControlRequest { PluginId = "heimdall.kiosk-browser", Operation = "restart" }), now.AddMinutes(-1));
        await SeedCommandAsync(factory, Guid.NewGuid(), "FILE_CHECK", "other-pc", now); // another client PC

        var controller = Controller(factory);
        var all = Items(await controller.List(pc));
        Assert.Equal(new[] { queued, overdue, legacy, dropped, delivered }, all.Select(i => i.Id));
        Assert.Equal(new[] { "queued", "failed", "delivered", "failed", "delivered" }, all.Select(i => i.Status));
        Assert.Equal(new[] { "PLUGIN_CONTROL", "SET_MASTER_POLICY", "TRIGGER_DIAGNOSTIC_SNAPSHOT", "UPDATE_CONFIG", "FILE_CHECK" }, all.Select(i => i.Type));
        Assert.Equal(new string?[] { null, "expired", null, "expired", null }, all.Select(i => i.Result));
        Assert.All(all, i => Assert.Null(i.CompletedAt));
        Assert.Equal(new DateTime?[] { null, null, null, null, deliveredAt.UtcDateTime }, all.Select(i => i.DeliveredAt));
        Assert.Equal("Eva Engineer", all[4].CreatedBy);
        Assert.Null(all[0].CreatedBy);
        Assert.Equal(now.AddMinutes(-1).UtcDateTime, all[0].CreatedAt);
        Assert.Equal(DateTimeKind.Utc, all[0].CreatedAt.Kind);

        Assert.Equal(new[] { queued }, Items(await controller.List(pc, "queued")).Select(i => i.Id));
        Assert.Equal(new[] { legacy, delivered }, Items(await controller.List(pc, " Delivered ")).Select(i => i.Id));
        Assert.Equal(new[] { overdue, dropped }, Items(await controller.List(pc, "failed")).Select(i => i.Id));
        Assert.Empty(Items(await controller.List(pc, "completed"))); // no agent reported an outcome for these commands
        Assert.Equal(5, Items(await controller.List(pc, "all")).Count);

        Assert.Equal(new[] { queued, overdue }, Items(await controller.List(pc, limit: 2)).Select(i => i.Id));
        Assert.Single(Items(await controller.List(pc, limit: 0)));   // clamped to 1
        Assert.Equal(5, Items(await controller.List(pc, limit: 100_000)).Count);
        Assert.IsType<BadRequestObjectResult>(await controller.List(pc, "pending"));
        Assert.IsType<NotFoundObjectResult>(await controller.List(Guid.NewGuid()));
    }

    [Fact]
    public async Task List_NeverReturnsPayloadsOrSignatures_AndTheSummaryUsesNonSecretFieldsOnly()
    {
        var factory = TestSupport.NewFactory("command-list-secrets");
        var pc = await SeedPcAsync(factory);
        var controller = Controller(factory).As(TestSupport.Caller(null, "u-eng", HeimdallRoles.SystemAdmin));

        // Queued through the real endpoints, as the UI does.
        Assert.IsType<OkObjectResult>(await controller.PluginControl(pc, new PluginControlRequest
        {
            PluginId = "heimdall.kiosk-browser",
            Operation = "configure",
            Enabled = true,
            Configuration = new System.Text.Json.Nodes.JsonObject { ["token"] = Secret, ["url"] = $"https://heimdall.example/terminal?token={Secret}" }
        }));
        Assert.IsType<OkObjectResult>(await controller.PluginControl(pc, new PluginControlRequest
        {
            PluginId = "heimdall.kiosk-browser",
            Operation = "action",
            ActionName = "navigate",
            Arguments = new System.Text.Json.Nodes.JsonObject { ["url"] = $"https://heimdall.example/?key={Secret}" }
        }));
        Assert.IsType<OkObjectResult>(await controller.UpdateConfig(pc, new AgentConfigUpdateDto { Config = new { ServerApiKey = Secret, ReportIntervalSeconds = 5 } }));
        // Other queue paths: a pushed policy and an unknown type whose payload is opaque.
        await SeedCommandAsync(factory, pc, "SET_MASTER_POLICY", $"{{\"AgentKey\":\"{Secret}\"}}", DateTimeOffset.UtcNow.AddMinutes(-5));
        await SeedCommandAsync(factory, pc, "INSTALL_PLUGIN", $"{{\"PluginId\":\"acme.scanner\",\"Version\":\"1.2.0\",\"PackageBase64\":\"{Secret}\"}}", DateTimeOffset.UtcNow.AddMinutes(-6));
        await SeedCommandAsync(factory, pc, "FUTURE_COMMAND", Secret, DateTimeOffset.UtcNow.AddMinutes(-7));

        string[] signatures;
        await using (var db = factory.CreateDbContext())
        {
            var stored = await db.QueuedAgentCommands.Where(c => c.ClientPcId == pc).ToListAsync();
            Assert.Equal(6, stored.Count);
            Assert.Equal(6, stored.Count(c => c.Payload.Contains(Secret))); // the secret really is in every stored payload
            signatures = stored.SelectMany(c => new[] { c.EnvelopeSignature, c.Signature, c.Nonce }).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToArray();
            Assert.NotEmpty(signatures);
        }

        var result = Assert.IsType<OkObjectResult>(await controller.List(pc));
        // The response as the API serializes it.
        var json = JsonSerializer.Serialize(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.DoesNotContain(Secret, json);
        Assert.All(signatures, s => Assert.DoesNotContain(s, json));
        foreach (var forbidden in new[] { "payload", "signature", "nonce", "targetMachineIdentifier", "token", "arguments" })
        {
            Assert.DoesNotContain(forbidden, json, StringComparison.OrdinalIgnoreCase);
        }
        using var doc = JsonDocument.Parse(json);
        var item = doc.RootElement.GetProperty("items")[0];
        Assert.Equal(new[] { "completedAt", "createdAt", "createdBy", "deliveredAt", "id", "result", "status", "summary", "type" },
            item.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));

        var summaries = Items(result).ToDictionary(i => i.Summary, i => i);
        Assert.Equal(new[]
        {
            "Future command", "Install plugin acme.scanner 1.2.0", "Plugin heimdall.kiosk-browser: action navigate",
            "Plugin heimdall.kiosk-browser: configure", "Set the master policy", "Update the agent configuration (2 settings)"
        }, summaries.Keys.OrderBy(k => k, StringComparer.Ordinal));
        // The commands queued through the endpoint record who queued them.
        Assert.Equal("u-eng", summaries["Plugin heimdall.kiosk-browser: configure"].CreatedBy);
        Assert.Null(summaries["Set the master policy"].CreatedBy);
    }

    private static string Bundle(string pluginId, string version, int fileLength) => JsonSerializer.Serialize(new PluginPackageBundle
    {
        Manifest = new PluginManifest { PluginId = pluginId, Name = "Acme scanner", Version = version, Entrypoint = "main.py" },
        Files = new Dictionary<string, string> { ["main.py"] = new string('x', fileLength) }
    });

    [Fact]
    public async Task InstallPluginBundles_AreListedFromTheirFirstCharacters_AndPrunedOnceTheyLeftTheQueue()
    {
        var factory = TestSupport.NewFactory("command-list-prune");
        var pc = await SeedPcAsync(factory);
        var bundle = Bundle("acme.scanner", "1.2.0", 300_000);
        var install = await SeedCommandAsync(factory, pc, "INSTALL_PLUGIN", bundle, DateTimeOffset.UtcNow.AddMinutes(-1));
        var expired = await SeedCommandAsync(factory, pc, "INSTALL_PLUGIN", Bundle("acme.old", "0.9.0", 50_000), DateTimeOffset.UtcNow.AddMinutes(-3),
            edit: c => c.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1));
        var small = await SeedCommandAsync(factory, pc, "FILE_CHECK", "C:\\a.csv", DateTimeOffset.UtcNow.AddMinutes(-2));
        var controller = Controller(factory).As(TestSupport.Caller(null, "u-admin", HeimdallRoles.SystemAdmin));

        // Queued: summarised from the payload's first characters, as the list query cuts it.
        Assert.Equal("Install plugin acme.scanner 1.2.0", Items(await controller.List(pc)).Single(i => i.Id == install).Summary);
        Assert.Equal("Install plugin acme.scanner 1.2.0",
            AgentCommandSummaries.Summarize("INSTALL_PLUGIN", bundle[..AgentCommandSummaries.SummaryPayloadLength], truncated: true));
        Assert.Equal("Update the agent configuration",
            AgentCommandSummaries.Summarize("UPDATE_CONFIG", "{\"PlcDrivers\":[{\"Name\":\"a\"},", truncated: true));

        // Delivered: the agent receives and verifies the whole signed bundle; the row keeps a stub with the summary.
        await using (var db = factory.CreateDbContext())
        {
            var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new Heimdall.Infrastructure.Repositories.ControllerRepository(db), factory,
                new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" }, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
            var response = await ingestion.ProcessSystemInfoAsync(new SystemInfoRequest
            {
                Hostname = "ipc",
                MachineIdentifier = MachineId,
                MacAddress = "00:00:00:00:00:09",
                LastOnline = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
            });
            var delivered = response.Commands.Single(c => c.Type == "INSTALL_PLUGIN");
            Assert.Equal(bundle, delivered.Payload);
            Assert.True(CommandSigningTests.AgentAuthenticator(DevSigner, MachineId).Authenticate(delivered).Accepted);
        }
        await using (var check = factory.CreateDbContext())
        {
            var stored = await check.QueuedAgentCommands.AsNoTracking().ToDictionaryAsync(c => c.Id);
            Assert.True(stored[install].Payload.Length < 500, stored[install].Payload);
            Assert.Contains(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(bundle))).ToLowerInvariant(), stored[install].Payload);
            Assert.True(stored[expired].Payload.Length < 500);
            Assert.Equal("C:\\a.csv", stored[small].Payload);
        }
        var listed = Items(await controller.List(pc)).ToDictionary(i => i.Id);
        Assert.Equal((AgentCommandSummaries.Delivered, "Install plugin acme.scanner 1.2.0"), (listed[install].Status, listed[install].Summary));
        Assert.Equal((AgentCommandSummaries.Failed, "Install plugin acme.old 0.9.0"), (listed[expired].Status, listed[expired].Summary));
    }

    [PostgresFact]
    public async Task List_CutsLargePayloadsInSql_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_command_list");
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var pc = await SeedPcAsync(factory);
        var install = await SeedCommandAsync(factory, pc, "INSTALL_PLUGIN", Bundle("acme.scanner", "1.2.0", 200_000), DateTimeOffset.UtcNow.AddMinutes(-1));
        var config = await SeedCommandAsync(factory, pc, "UPDATE_CONFIG", "{\"HeartbeatIntervalSeconds\":30,\"WatchdogEnabled\":true}", DateTimeOffset.UtcNow.AddMinutes(-2));

        var listed = Items(await Controller(factory).As(TestSupport.Caller(null, "u-admin", HeimdallRoles.SystemAdmin)).List(pc)).ToDictionary(i => i.Id);
        Assert.Equal("Install plugin acme.scanner 1.2.0", listed[install].Summary);
        Assert.Equal("Update the agent configuration (2 settings)", listed[config].Summary);
    }

    [Fact]
    public void Summary_DescribesKnownTypes_AndStaysShort()
    {
        static string Of(string type, string payload) => AgentCommandSummaries.Summarize(new QueuedAgentCommand { Type = type, Payload = payload });
        Assert.Equal("Check file C:\\Recipes\\line1.csv", Of("FILE_CHECK", "C:\\Recipes\\line1.csv"));
        Assert.Equal("Update the agent configuration", Of("UPDATE_CONFIG", "not json"));
        Assert.Equal("Update the agent configuration (1 setting)", Of("UPDATE_CONFIG", "{\"a\":{\"b\":1}}"));
        Assert.Equal("Plugin p1: stop", Of("PLUGIN_CONTROL", "{\"pluginId\":\"p1\",\"operation\":\"stop\",\"actionName\":\"ignored\"}"));
        Assert.Equal("Control a plugin", Of("PLUGIN_CONTROL", "[]"));
        Assert.Equal("Install a plugin", Of("INSTALL_PLUGIN", "{}"));
        Assert.Equal("Update the trust bundle", Of("SET_MASTER_POLICY", Heimdall.Backend.Api.Services.Pki.TrustBundleDistributor.PayloadPrefix + "[]}"));
        Assert.Equal("Capture a diagnostic snapshot", Of("TRIGGER_DIAGNOSTIC_SNAPSHOT", "{}"));
        Assert.Equal("Command", Of("", ""));
        Assert.Equal(160, Of("FILE_CHECK", new string('x', 500)).Length);
        // A long value in a named field is not echoed (it is not an identifier).
        Assert.Equal("Control a plugin", Of("PLUGIN_CONTROL", $"{{\"pluginId\":\"{new string('a', 300)}\",\"operation\":\"stop\"}}"));
    }

    [Fact]
    public async Task List_IsScopedToTheCallersOrganization()
    {
        var factory = TestSupport.NewFactory("command-list-scope");
        var pcA = await SeedPcAsync(factory, "org-a");
        var pcB = await SeedPcAsync(factory, "org-b");
        var own = await SeedCommandAsync(factory, pcA, "FILE_CHECK", "a.csv", DateTimeOffset.UtcNow.AddMinutes(-2), "org-a");
        // Queued while the PC belonged to org-b, before it changed hands.
        await SeedCommandAsync(factory, pcA, "FILE_CHECK", "previous-owner.csv", DateTimeOffset.UtcNow.AddMinutes(-3), "org-b");
        await SeedCommandAsync(factory, pcB, "FILE_CHECK", "b.csv", DateTimeOffset.UtcNow.AddMinutes(-1), "org-b");

        var authorization = MachineGroupWriteScopeTests.BuildAuthorization();
        var engineerA = Controller(factory, authorization).As(TestSupport.Caller("org-a", "u-eng", HeimdallRoles.Engineer));
        Assert.Equal(new[] { own }, Items(await engineerA.List(pcA)).Select(i => i.Id));
        Assert.IsType<NotFoundObjectResult>(await engineerA.List(pcB));
        // No active organization: nothing.
        Assert.IsType<NotFoundObjectResult>(await Controller(factory, authorization).As(TestSupport.Caller(null, "u-none", HeimdallRoles.Engineer)).List(pcA));

        var platform = Controller(factory, authorization).As(TestSupport.PlatformAdmin());
        Assert.Equal(2, Items(await platform.List(pcA)).Count);
        Assert.Single(Items(await platform.List(pcB)));
    }

    private static SystemInfoRequest Heartbeat() => new()
    {
        Hostname = "ipc",
        MachineIdentifier = MachineId,
        MacAddress = "00:00:00:00:00:09",
        LastOnline = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow)
    };

    private static async Task<SystemInfoResponse> ReportAsync(TestDbContextFactory factory, Func<SystemInfoResponse, Task<bool>>? deliver)
    {
        await using var db = factory.CreateDbContext();
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new Heimdall.Infrastructure.Repositories.ControllerRepository(db), factory,
            new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" }, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        return await ingestion.ProcessSystemInfoAsync(Heartbeat(), deliverCommands: deliver);
    }

    [Fact]
    public async Task Commands_CountAsDelivered_OnlyOnceTheirPublishSucceeded()
    {
        var factory = TestSupport.NewFactory("command-delivery");
        var pc = await SeedPcAsync(factory);
        var bundle = Bundle("acme.scanner", "1.2.0", 20_000);
        var install = await SeedCommandAsync(factory, pc, "INSTALL_PLUGIN", bundle, DateTimeOffset.UtcNow.AddMinutes(-1));
        async Task<QueuedAgentCommand> Stored()
        {
            await using var db = factory.CreateDbContext();
            return await db.QueuedAgentCommands.AsNoTracking().SingleAsync(c => c.Id == install);
        }

        // The backend's MQTT client is reconnecting: the publish fails, or throws.
        var failed = await ReportAsync(factory, _ => Task.FromResult(false));
        Assert.Empty(failed.Commands);
        var queued = await Stored();
        Assert.False(queued.IsProcessed);
        Assert.Null(queued.DeliveredAt);
        Assert.Equal(bundle, queued.Payload); // the signed payload is kept for the next attempt
        Assert.Empty((await ReportAsync(factory, _ => throw new InvalidOperationException("broker gone"))).Commands);
        Assert.False((await Stored()).IsProcessed);

        // The next report's publish succeeds: delivered, with the payload it was signed over.
        SystemInfoResponse? sent = null;
        var delivered = await ReportAsync(factory, response => { sent = response; return Task.FromResult(true); });
        Assert.Equal(bundle, Assert.Single(sent!.Commands).Payload);
        Assert.True(CommandSigningTests.AgentAuthenticator(DevSigner, MachineId).Authenticate(sent.Commands[0]).Accepted);
        Assert.Single(delivered.Commands);
        var done = await Stored();
        Assert.True(done.IsProcessed);
        Assert.NotNull(done.DeliveredAt);

        // Nothing is sent twice.
        var nothing = 0;
        Assert.Empty((await ReportAsync(factory, _ => { nothing++; return Task.FromResult(true); })).Commands);
        Assert.Equal(0, nothing);
    }

    [Fact]
    public async Task MqttIngestion_KeepsCommandsQueued_WhenItCannotPublishThem()
    {
        var factory = TestSupport.NewFactory("command-delivery-mqtt");
        var pc = await SeedPcAsync(factory);
        var command = await SeedCommandAsync(factory, pc, "FILE_CHECK", "C:\\a.csv", DateTimeOffset.UtcNow.AddMinutes(-1));
        var services = new ServiceCollection();
        services.AddSingleton<Microsoft.EntityFrameworkCore.IDbContextFactory<AppDbContext>>(factory);
        services.AddScoped(_ => factory.CreateDbContext());
        services.AddScoped<Heimdall.Infrastructure.Repositories.IControllerRepository>(sp => new Heimdall.Infrastructure.Repositories.ControllerRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ITelemetryIngestionService>(sp => new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance,
            sp.GetRequiredService<Heimdall.Infrastructure.Repositories.IControllerRepository>(), factory,
            new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" }, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build()));
        await using var provider = services.BuildServiceProvider();
        var options = Microsoft.Extensions.Options.Options.Create(new Heimdall.Contracts.Mqtt.MqttOptions { EmbeddedBrokerEnabled = false });
        var broker = new Heimdall.Backend.Api.Services.Mqtt.MqttBrokerService(NullLogger<Heimdall.Backend.Api.Services.Mqtt.MqttBrokerService>.Instance, options,
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" });
        // Never started: its MQTT client is not connected, so every publish fails.
        var mqtt = new Heimdall.Backend.Api.Services.Mqtt.MqttIngestionHostedService(NullLogger<Heimdall.Backend.Api.Services.Mqtt.MqttIngestionHostedService>.Instance, broker,
            provider.GetRequiredService<IServiceScopeFactory>(), options, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

        await mqtt.ProcessItemAsync(new Heimdall.Backend.Api.Services.Mqtt.MqttIngestionItem(MachineId, $"heimdall/devices/{MachineId}/system_info",
            Heimdall.Contracts.Mqtt.MqttTopics.SystemInfoChannel, Google.Protobuf.MessageExtensions.ToByteArray(Heartbeat()), null, DateTimeOffset.UtcNow), CancellationToken.None);

        await using var check = factory.CreateDbContext();
        var stored = await check.QueuedAgentCommands.AsNoTracking().SingleAsync(c => c.Id == command);
        Assert.False(stored.IsProcessed);
        Assert.Null(stored.DeliveredAt);
        Assert.NotNull((await check.ClientPcs.AsNoTracking().SingleAsync(p => p.Id == pc)).LastOnline); // the report itself was applied
    }
}

/// <summary>Delivery bookkeeping on the ingestion path and the list endpoint through the real pipeline.</summary>
public sealed class AgentCommandListEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string Secret = "kiosk-token-http-7c2e";
    private readonly CustomWebApplicationFactory _factory;

    public AgentCommandListEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (db.AuthSessions.Any(s => s.Token == "command-list-tok-technician")) return;
        db.AuthUsers.Add(new AuthUser { Id = "usr-command-list-tech", Name = "Command Technician", Email = "command-list-tech@fake-factory.internal", Role = HeimdallRoles.Technician });
        db.AuthSessions.Add(new AuthSession { Id = "s-command-list-tech", Token = "command-list-tok-technician", UserId = "usr-command-list-tech", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        db.SaveChanges();
    }

    [Fact]
    public async Task QueuedCommands_AreListed_ThenDeliveredOrExpiredByTheAgentsNextReport_AndTechniciansAreForbidden()
    {
        var report = new SystemInfoRequest { Hostname = "IPC-CMD-LIST-01", MachineIdentifier = "HW-CMD-LIST-01", MacAddress = "00:1B:44:11:3A:C2" };
        async Task<SystemInfoResponse> ReportAsync()
        {
            using var scope = _factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ITelemetryIngestionService>().ProcessSystemInfoAsync(report);
        }
        Assert.True((await ReportAsync()).Success);
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        Guid id;
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            id = (await db.ClientPcs.SingleAsync(p => p.MachineIdentifier == "HW-CMD-LIST-01")).Id;
        }

        var admin = _factory.CreateClient(); // the Test environment authenticates anonymous calls as the dev administrator
        var configure = await admin.PostAsJsonAsync($"/api/v1/AgentCommand/{id}/plugin-control",
            new { pluginId = "heimdall.kiosk-browser", operation = "configure", configuration = new { token = Secret } });
        Assert.Equal(HttpStatusCode.OK, configure.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/v1/AgentCommand/{id}/plugin-control",
            new { pluginId = "heimdall.kiosk-browser", operation = "restart" })).StatusCode);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            // The restart expires before the agent reports again.
            var restart = (await db.QueuedAgentCommands.Where(c => c.ClientPcId == id).ToListAsync()).Single(c => c.Payload.Contains("restart"));
            restart.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-5);
            await db.SaveChangesAsync();
        }

        var raw = await admin.GetStringAsync($"/api/v1/AgentCommand/{id}?status=queued");
        Assert.DoesNotContain(Secret, raw);
        Assert.DoesNotContain("payload", raw, StringComparison.OrdinalIgnoreCase);
        var queued = JsonDocument.Parse(raw).RootElement.GetProperty("items").EnumerateArray().Single();
        Assert.Equal("PLUGIN_CONTROL", queued.GetProperty("type").GetString());
        Assert.Equal("queued", queued.GetProperty("status").GetString());
        Assert.Equal("Plugin heimdall.kiosk-browser: configure", queued.GetProperty("summary").GetString());
        Assert.EndsWith("Z", queued.GetProperty("createdAt").GetString());
        Assert.False(string.IsNullOrEmpty(queued.GetProperty("createdBy").GetString()));
        Assert.Equal(JsonValueKind.Null, queued.GetProperty("deliveredAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, queued.GetProperty("completedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, queued.GetProperty("result").ValueKind);

        // The agent's next report fetches the live command and drops the expired one.
        Assert.Single((await ReportAsync()).Commands);
        var after = (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/AgentCommand/{id}")).GetProperty("items").EnumerateArray()
            .ToDictionary(i => i.GetProperty("summary").GetString()!);
        Assert.Equal(2, after.Count);
        var delivered = after["Plugin heimdall.kiosk-browser: configure"];
        Assert.Equal("delivered", delivered.GetProperty("status").GetString());
        Assert.EndsWith("Z", delivered.GetProperty("deliveredAt").GetString());
        var failed = after["Plugin heimdall.kiosk-browser: restart"];
        Assert.Equal("failed", failed.GetProperty("status").GetString());
        Assert.Equal("expired", failed.GetProperty("result").GetString());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("deliveredAt").ValueKind);
        Assert.Equal(0, (await admin.GetFromJsonAsync<JsonElement>($"/api/v1/AgentCommand/{id}?status=queued")).GetProperty("items").GetArrayLength());

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync($"/api/v1/AgentCommand/{id}?status=nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/AgentCommand/{Guid.NewGuid()}")).StatusCode);

        var technician = _factory.CreateClient();
        technician.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "command-list-tok-technician");
        Assert.Equal(HttpStatusCode.Forbidden, (await technician.GetAsync($"/api/v1/AgentCommand/{id}")).StatusCode);
    }
}
