using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.LocalApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The agent's local HTTP API: loopback default, redacted configuration, key-protected writes.
/// </summary>
public class AgentLocalApiSecurityTests : IDisposable
{
    private const string TestKey = "test-local-api-key-0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_localapi_" + Guid.NewGuid().ToString("N"));

    public AgentLocalApiSecurityTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        TestDirectory.TryDelete(_root);
    }

    [Fact]
    public void Binding_DefaultsToLoopback()
    {
        string urls = LocalApiBinding.ResolveUrls(_ => null);
        Assert.Equal("http://127.0.0.1:5998", urls);
        Assert.Empty(LocalApiBinding.NonLoopbackUrls(urls));
    }

    [Fact]
    public void Binding_ExplicitUrlsWin_AndNonLoopbackOnesAreReported()
    {
        string urls = LocalApiBinding.ResolveUrls(name => name == "AGENT_URLS" ? "http://0.0.0.0:5998;http://localhost:5999;http://[::1]:6000" : null);
        Assert.Equal(new[] { "http://0.0.0.0:5998" }, LocalApiBinding.NonLoopbackUrls(urls));
        Assert.Single(LocalApiBinding.NonLoopbackUrls("http://*:5998"));
    }

    [Fact]
    public void Key_FromEnvironment_WinsAndWritesNoFile()
    {
        string file = Path.Combine(_root, "local-api.key");
        var key = LocalApiKey.Resolve(name => name == LocalApiKey.EnvironmentVariable ? TestKey : null, file);

        Assert.Equal(LocalApiKeySource.Environment, key.Source);
        Assert.True(key.Matches(TestKey));
        Assert.False(key.Matches(TestKey + "x"));
        Assert.False(key.Matches(null));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void Key_IsGeneratedOnce_PersistedOwnerOnly_AndReused()
    {
        string file = Path.Combine(_root, "state", "local-api.key");
        var first = LocalApiKey.Resolve(_ => null, file);
        Assert.Equal(LocalApiKeySource.Generated, first.Source);
        Assert.True(File.Exists(file));

        string stored = File.ReadAllText(file).Trim();
        Assert.True(stored.Length >= 40, "a generated key carries 256 bits");
        Assert.True(first.Matches(stored));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }

        var second = LocalApiKey.Resolve(_ => null, file);
        Assert.Equal(LocalApiKeySource.KeyFile, second.Source);
        Assert.True(second.Matches(stored));
    }

    [Fact]
    public void Key_DamagedFile_IsReplaced()
    {
        string file = Path.Combine(_root, "local-api.key");
        File.WriteAllText(file, "short");
        var key = LocalApiKey.Resolve(_ => null, file);
        Assert.Equal(LocalApiKeySource.Generated, key.Source);
        Assert.False(key.Matches("short"));
        Assert.True(key.Matches(File.ReadAllText(file).Trim()));
    }

    [Fact]
    public void Redactor_HidesSecrets_KeepsEmptyOnesAndEverythingElse()
    {
        var config = new AgentConfig { ExtensionApiKey = "super-secret", BackendUrl = "http://backend:5001", ServerPublicKey = "PUBLIC" };
        config.AdditionalProperties = new Dictionary<string, JsonElement>
        {
            ["MqttPassword"] = JsonSerializer.SerializeToElement("pw"),
            ["Nested"] = JsonSerializer.SerializeToElement(new { client_secret = "s", Harmless = 1 })
        };

        var json = AgentConfigRedactor.Redact(config).ToJsonString();

        Assert.DoesNotContain("super-secret", json);
        Assert.DoesNotContain("\"pw\"", json);
        Assert.DoesNotContain("\"s\"", json);
        Assert.Contains("\"extensionApiKey\":\"***\"", json);
        Assert.Contains("http://backend:5001", json);
        Assert.Contains("PUBLIC", json); // a public key is not a secret

        var empty = AgentConfigRedactor.Redact(new AgentConfig()).ToJsonString();
        Assert.Contains("\"extensionApiKey\":\"\"", empty);
    }

    [Fact]
    public async Task ConfigApi_RedactsPluginValuesTheSchemaMarksSecret_AndEveryValueOfAnUnknownPlugin()
    {
        var config = new AgentConfig();
        config.Plugins["acme.reader"] = new PluginSettings
        {
            Configuration = new System.Text.Json.Nodes.JsonObject { ["accessKey"] = "AK-123-SECRET", ["pin"] = "4711-SECRET", ["host"] = "plc-1.plant.local" }
        };
        config.Plugins["unknown.plugin"] = new PluginSettings
        {
            Configuration = new System.Text.Json.Nodes.JsonObject { ["sharedKey"] = "SK-SECRET", ["unset"] = null }
        };
        var schema = new Heimdall.Contracts.Plugins.PluginConfigurationSchema
        {
            Properties =
            {
                ["accessKey"] = new Heimdall.Contracts.Plugins.PluginConfigurationProperty { Secret = true },
                ["pin"] = new Heimdall.Contracts.Plugins.PluginConfigurationProperty { Type = "string", Secret = true },
                ["host"] = new Heimdall.Contracts.Plugins.PluginConfigurationProperty()
            }
        };

        var json = AgentConfigRedactor.Redact(config, id => id == "acme.reader" ? schema : null).ToJsonString();
        Assert.DoesNotContain("SECRET", json);
        Assert.Contains("plc-1.plant.local", json); // not secret by its schema
        Assert.Contains("\"accessKey\":\"***\"", json);
        Assert.Contains("\"sharedKey\":\"***\"", json); // unknown plugin: every value
        Assert.Contains("\"unset\":null", json);

        // The open endpoint itself (no plugin manager here: no schema is known, nothing leaks).
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config, AgentPaths.ForRoot(_root));
        await using var app = await StartAsync(configService);
        using var client = app.GetTestClient();
        var get = await client.GetStringAsync("/api/config");
        Assert.DoesNotContain("SECRET", get);
        Assert.Contains("\"pin\":\"***\"", get);
    }

    [Fact]
    public async Task ConfigApi_GetIsRedacted_PostNeedsTheKey()
    {
        var config = new AgentConfig { ExtensionApiKey = "super-secret", BackendUrl = "http://old:5001" };
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config, AgentPaths.ForRoot(_root));
        await using var app = await StartAsync(configService);
        using var client = app.GetTestClient();

        var get = await client.GetStringAsync("/api/config");
        Assert.DoesNotContain("super-secret", get);
        Assert.Contains("http://old:5001", get);

        var noKey = await client.PostAsJsonAsync("/api/config", new { backendUrl = "http://evil:5001" });
        Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

        using (var wrong = new HttpRequestMessage(HttpMethod.Post, "/api/config") { Content = JsonContent.Create(new { backendUrl = "http://evil:5001" }) })
        {
            wrong.Headers.Add(LocalApiKey.HeaderName, "wrong-key-wrong-key");
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);
        }
        Assert.Equal("http://old:5001", configService.Config.BackendUrl);

        using var authorized = new HttpRequestMessage(HttpMethod.Post, "/api/config") { Content = JsonContent.Create(new { backendUrl = "http://new:5001" }) };
        authorized.Headers.Add(LocalApiKey.HeaderName, TestKey);
        var ok = await client.SendAsync(authorized);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("http://new:5001", configService.Config.BackendUrl);
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("[::1]", true)]
    [InlineData("10.20.5.17", true)]          // an address: no page can be served from it but the agent's own
    [InlineData("localhost", true)]
    [InlineData("LOCALHOST.", true)]
    [InlineData("IPC-LINE01", true)]          // this machine's name
    [InlineData("ipc-line01.plant.local", true)] // AGENT_URLS host name
    [InlineData("agent.plant.local", true)]   // AGENT_ALLOWED_HOSTS
    [InlineData("rb.attacker.example", false)] // DNS rebinding: the attacker's name pointed at 127.0.0.1
    [InlineData("localhost.attacker.example", false)]
    [InlineData("127.0.0.1.nip.io", false)]
    public void HostFilter_AnswersOnlyAddressesAndKnownNames(string host, bool allowed)
    {
        var names = LocalApiBinding.AllowedHostNames("http://0.0.0.0:5998;http://ipc-line01.plant.local:5999",
            name => name == LocalApiBinding.AllowedHostsEnvironmentVariable ? " agent.plant.local ;other.example" : null, "ipc-line01");
        Assert.Equal(allowed, LocalApiBinding.IsAllowedHost(host, names));
    }

    [Fact]
    public async Task HostFilter_RefusesARebindingPage_BeforeAnyRoute_AndKeepsLocalCallersWorking()
    {
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance,
            new AgentConfig { BackendUrl = "http://backend.plant.local:5001" }, AgentPaths.ForRoot(_root));
        await using var app = await StartAsync(configService, hostFilter: true);
        using var client = app.GetTestClient();

        // A page served from rb.attacker.example whose name now resolves to 127.0.0.1 (same-origin fetch).
        var rebound = await client.GetAsync("http://rb.attacker.example:5998/api/config");
        Assert.Equal(HttpStatusCode.BadRequest, rebound.StatusCode);
        Assert.DoesNotContain("backend.plant.local", await rebound.Content.ReadAsStringAsync());

        // The tray (http://127.0.0.1:5998), browsers on localhost or the IPv6 loopback, and callers of a
        // widened binding by address keep working.
        foreach (var origin in new[] { "http://127.0.0.1:5998", "http://localhost:5998", "http://[::1]:5998", "http://10.20.5.17:5998" })
        {
            var ok = await client.GetAsync(origin + "/api/config");
            Assert.True(ok.StatusCode == HttpStatusCode.OK, $"{origin}: {(int)ok.StatusCode} {await ok.Content.ReadAsStringAsync()}");
        }
    }

    private static async Task<WebApplication> StartAsync(ConfigurationService configService, bool hostFilter = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        // As the agent's own appsettings.json (the test directory carries the backend's host list).
        builder.Configuration["AllowedHosts"] = "*";
        builder.Services.AddSingleton(configService);
        builder.Services.AddSingleton<ILocalApiKey>(LocalApiKey.Resolve(name => name == LocalApiKey.EnvironmentVariable ? TestKey : null, "unused"));
        var app = builder.Build();
        if (hostFilter)
        {
            app.UseLocalApiHostFilter(LocalApiBinding.AllowedHostNames(LocalApiBinding.DefaultUrls, _ => null, "ipc-line01"));
        }
        app.MapConfigApi();
        await app.StartAsync();
        return app;
    }
}
