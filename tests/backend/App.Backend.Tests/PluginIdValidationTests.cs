using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using App.Agent.Daemon;
using App.Agent.Daemon.CommandHandling;
using App.Agent.Daemon.Extensions;
using App.Agent.Daemon.Infrastructure.Persistence;
using App.Agent.Daemon.Infrastructure.Plugins;
using App.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using App.Agent.Daemon.Interfaces;
using App.Agent.Daemon.LocalApi;
using App.Contracts.Errors;
using App.Contracts.Plugins;
using App.Contracts.Sanitization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Review findings main-15 / plugins-12: plugin ids "." and ".." survived every check, so the per-plugin directories
/// collapsed onto their parents (an UNINSTALL_PLUGIN ".." deleted the agent's install directory). Ids are now lower-case
/// slugs (PluginIds), checked by the backend and at every agent entry point, every derived directory is a strict child of
/// its root, and only an installed plugin's sandbox is purged.
/// </summary>
public class PluginIdValidationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_plugin_ids_" + Guid.NewGuid().ToString("N"));

    public PluginIdValidationTests() => Directory.CreateDirectory(_root);

    public void Dispose() => TestDirectory.TryDelete(_root);

    /// <summary>Every id the code, the tests, the documentation and the examples use today (the dev database has no plugins).</summary>
    public static TheoryData<string> IdsInUse => new()
    {
        "heimdall.kiosk-browser", "spindle-vibration-monitor", "spindle-vibration", "beckhoff-ads-advanced", "heimdall-python-runtime",
        "spindle-monitor", "collector", "recipe-sync", "plc-writer", "telemetry-sensor", "vibration-probe", "dev-sensor", "tampered-plugin",
        "traversal-exploit", "escape", "probe", "svc", "svc.on", "svc.off", "test.service", "heimdall.test", "on.plugin", "off.plugin",
        "p", "x", "a_b", "9lives", new string('a', PluginIds.MaxLength)
    };

    [Theory]
    [MemberData(nameof(IdsInUse))]
    public void IdsInUse_StayValid(string id)
    {
        Assert.Null(PluginIds.Problem(id));
        Assert.Equal(id, PluginIds.Canonicalize(id));
        Assert.Empty(PluginManifestRules.Validate(new PluginManifest { PluginId = id, Version = "1.0.0", Entrypoint = "main.py" }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    [InlineData(".hidden")]
    [InlineData("trailing.")]
    [InlineData("-lead")]
    [InlineData("_lead")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("../etc")]
    [InlineData("a b")]
    [InlineData("a\nb")]
    [InlineData("Collector")]
    [InlineData("café")]
    [InlineData("con")]
    [InlineData("nul.plugin")]
    [InlineData("com1")]
    public void UnsafeIds_AreRefused_ByTheSharedManifestRules(string? id)
    {
        Assert.NotNull(PluginIds.Problem(id));
        Assert.Contains(PluginManifestRules.Validate(new PluginManifest { PluginId = id!, Version = "1.0.0", Entrypoint = "main.py" }),
            p => p.Contains("PluginId"));
        Assert.Contains(PluginManifestRules.Validate(new PluginManifest
        {
            PluginId = "probe", Version = "1.0.0", Entrypoint = "main.py",
            Dependencies = new List<PluginDependency> { new() { PluginId = id ?? "" } }
        }), p => p.Contains("PluginId") || p.Contains("dependency"));
    }

    [Fact]
    public void TooLongIds_AreRefused_AndCallersIdsAreLookedUpCaseInsensitively()
    {
        Assert.Contains("longer than", PluginIds.Problem(new string('a', PluginIds.MaxLength + 1)));
        // An id from a command or a route is trimmed and lower-cased before it is checked; a manifest id is checked as written.
        Assert.Equal("collector", PluginIds.Canonicalize(" Collector "));
        Assert.Null(PluginIds.Canonicalize(".."));
        Assert.Null(PluginIds.Canonicalize("A/B"));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("...")]
    public void ToSafeToken_NeverReturnsADotSegment(string input)
    {
        Assert.Equal("unknown", StringSanitizer.ToSafeToken(input));
        Assert.Equal("fallback", StringSanitizer.ToSafeToken(input, "fallback"));
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/../..")]
    [InlineData("")]
    public void EveryDerivedDirectory_IsAStrictChildOfItsRoot(string id)
    {
        Assert.Throws<ArgumentException>(() => PluginDirectories.ChildOf(_root, id));

        var (sandbox, _, host, _) = Agent();
        Assert.Throws<ArgumentException>(() => sandbox.GetSandboxDirectory(id));
        Assert.Throws<ArgumentException>(() => host.DataDirectoryFor(id));
        var store = new FilePluginStore(Path.Combine(_root, "state", "plugins"));
        Assert.ThrowsAny<ArgumentException>(() => store.Save(new StoredPlugin(id, new PluginPackageBundle(), null, DateTimeOffset.UtcNow)));
        Assert.ThrowsAny<ArgumentException>(() => store.Delete(id));
        Assert.False(Directory.Exists(Path.Combine(_root, "state", "plugins")));
    }

    [Fact]
    public void DerivedDirectories_UseTheCanonicalId()
    {
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "svc.on"), PluginDirectories.ChildOf(_root, "Svc.On"));
        var (sandbox, _, _, _) = Agent();
        Assert.Equal(Path.Combine(_root, "install", "sandboxes", "probe"), sandbox.GetSandboxDirectory("probe"));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    public async Task UninstallCommand_WithADotId_IsRefused_AndDeletesNothing(string id)
    {
        var (_, manager, host, config) = Agent();
        string install = Path.Combine(_root, "install");
        File.WriteAllText(Path.Combine(install, "heimdall-agent.dll"), "the agent");
        Directory.CreateDirectory(Path.Combine(install, "sandboxes", "other"));
        File.WriteAllText(Path.Combine(install, "sandboxes", "other", "main.py"), "print('other')");
        var handler = new CommandHandler(config, new NoFileScanner(), NullLogger<CommandHandler>.Instance, manager, authenticator: new AcceptAll(), pluginHost: host);

        var result = await handler.HandleCommandAsync(new App.Shared.Protos.ServerCommand { Type = "UNINSTALL_PLUGIN", Payload = id });

        Assert.False(result.Success);
        Assert.Equal(ErrorCode.InvalidInput, result.ErrorCode);
        Assert.False(await manager.UninstallPluginAsync(id));
        Assert.True(File.Exists(Path.Combine(install, "heimdall-agent.dll")));
        Assert.True(File.Exists(Path.Combine(install, "sandboxes", "other", "main.py")));

        // The other plugin commands refuse the id the same way.
        foreach (var (type, payload) in new[] { ("EXECUTE_PLUGIN", id), ("PLUGIN_CONTROL", "{\"pluginId\":\"" + id + "\",\"operation\":\"rollback\"}") })
        {
            var refused = await handler.HandleCommandAsync(new App.Shared.Protos.ServerCommand { Type = type, Payload = payload });
            Assert.False(refused.Success);
            Assert.Equal(ErrorCode.InvalidInput, refused.ErrorCode);
        }
    }

    [Fact]
    public async Task Uninstall_OfAPluginThatIsNotInstalled_LeavesItsSandboxAlone()
    {
        var (_, manager, _, _) = Agent();
        string ghost = Path.Combine(_root, "install", "sandboxes", "ghost");
        Directory.CreateDirectory(ghost);
        File.WriteAllText(Path.Combine(ghost, "main.py"), "print('not installed')");

        Assert.False(await manager.UninstallPluginAsync("ghost"));
        Assert.True(File.Exists(Path.Combine(ghost, "main.py")));
    }

    [Fact]
    public async Task Install_OfABundleNamedDotDot_IsRefusedBeforeAnythingElse_AndWritesNothing()
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Production", SandboxesDirectory = Path.Combine(_root, "install", "sandboxes") });
        var store = new FilePluginStore(Path.Combine(_root, "state", "plugins"));
        var manager = new PluginManager(config, TestPlugins.UnconfinedSandbox(config), new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, store);

        var result = await manager.InstallPluginAsync(new PluginPackageBundle
        {
            Manifest = new PluginManifest { PluginId = "..", Name = "Escape", Version = "1.0.0", Entrypoint = "main.py" },
            Files = new Dictionary<string, string> { ["main.py"] = "print('planted')" }
        });

        Assert.False(result.Success);
        Assert.Equal(ErrorCode.InvalidInput, result.ErrorCode);
        Assert.Contains("PluginId '..'", result.Message);
        Assert.False(Directory.Exists(Path.Combine(_root, "state")));
        Assert.DoesNotContain(Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories), p => p.EndsWith("main.py") || p.EndsWith(".json"));
    }

    [Fact]
    public async Task LocalApi_RefusesARouteIdThatIsNotAPluginId_AndFindsAnyCasing()
    {
        var (sandbox, manager, host, config) = Agent(new FakeBuiltInPlugin("svc"));
        const string key = "local-key-for-tests";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPluginManager>(manager);
        builder.Services.AddSingleton<IPluginHost>(host);
        builder.Services.AddSingleton(new KioskBrowserPlugin(new BrowserLocator(_ => false, _ => null, isWindows: false), new FakeSessionProbe(), () => new FakeCdpClient(), _ => null));
        builder.Services.AddSingleton<IPluginSecretProvider>(new EnvironmentPluginSecretProvider(_ => null));
        builder.Services.AddSingleton(new ConfigurationService(NullLogger<ConfigurationService>.Instance, config.Config, AgentPaths.ForRoot(_root)));
        builder.Services.AddSingleton<ILocalApiKey>(LocalApiKey.Resolve(name => name == LocalApiKey.EnvironmentVariable ? key : null, "unused"));
        await using var app = builder.Build();
        app.MapPluginApi();
        await app.StartAsync();
        using var client = app.GetTestClient();

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/plugins/Bad%20Id")).StatusCode);
        foreach (var (method, path) in new[] { (HttpMethod.Post, "start"), (HttpMethod.Post, "stop"), (HttpMethod.Post, "restart"), (HttpMethod.Post, "rollback"), (HttpMethod.Put, "settings"), (HttpMethod.Post, "actions/reload") })
        {
            using var request = new HttpRequestMessage(method, "/api/plugins/a%5C..%5C../" + path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            request.Headers.Add(LocalApiKey.HeaderName, key);
            var response = await client.SendAsync(request);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{method} {path}: {response.StatusCode}");
            Assert.Contains("PluginId", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/plugins/SVC")).StatusCode);
        await host.StopAllAsync();
    }

    private (PluginSandboxService Sandbox, PluginManager Manager, PluginHost Host, InMemoryConfigService Config) Agent(params IBuiltInPlugin[] builtIns)
    {
        Directory.CreateDirectory(Path.Combine(_root, "install"));
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "install", "sandboxes") });
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, builtInPlugins: builtIns, agentVersion: "2.0.0");
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance,
            new FakeProcessLauncher(), dataRoot: Path.Combine(_root, "state", "plugins"), tuneOptions: o => PluginTestDoubles.FastOptions(o.RestartPolicy));
        return (sandbox, manager, host, config);
    }

    private sealed class AcceptAll : ICommandAuthenticator
    {
        public CommandAuthentication Authenticate(App.Shared.Protos.ServerCommand command) => CommandAuthentication.Accept("test");
    }

    private sealed class NoFileScanner : IFileSystemScanner
    {
        public IEnumerable<DiscoveredAsset> ScanDirectory(string rootPath, System.Threading.CancellationToken ct = default) => Array.Empty<DiscoveredAsset>();
    }
}
