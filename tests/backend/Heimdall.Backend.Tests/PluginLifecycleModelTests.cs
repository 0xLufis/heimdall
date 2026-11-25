using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Plugin model: schema-1 manifests keep working, schema-2 manifests declare kind / capabilities /
/// compatibility / dependencies / configuration; the capability policy is enforced at install, at run and
/// in the plugin context; upgrades keep the previous version, downgrades are refused, rollback swaps back.
/// </summary>
public class PluginLifecycleModelTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_plugin_model_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirectory.TryDelete(_root);

    private PluginManager Manager(InMemoryConfigService? config = null, IPluginStore? store = null, IEnumerable<IBuiltInPlugin>? builtIns = null, string agentVersion = "2.0.0")
    {
        config ??= new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sandboxes") }.Trusting());
        return new PluginManager(config, TestPlugins.UnconfinedSandbox(config),
            new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance), NullLogger<PluginManager>.Instance,
            store, builtIns, agentVersion);
    }

    /// <summary>A double-signed bundle (TestPluginSigning): plugin dev mode exists only in dev builds.</summary>
    private static PluginPackageBundle Bundle(string id = "probe", string version = "1.0.0", Action<PluginManifest>? _ = null, PluginManifest? manifest = null) =>
        TestPluginSigning.Sign(UnsignedBundle(id, version, manifest));

    private static PluginPackageBundle UnsignedBundle(string id = "probe", string version = "1.0.0", PluginManifest? manifest = null) => new()
    {
        Manifest = manifest ?? new PluginManifest { PluginId = id, Name = id, Version = version, Entrypoint = "main.py", RuntimeType = "Python" },
        Files = new Dictionary<string, string> { ["main.py"] = $"print('{version}')" }
    };

    // ---------------------------------------------------------------- manifest compatibility

    [Fact]
    public void SchemaOneManifestJson_FromOlderBackends_StillDeserializesAndNormalizesToALegacyCommandPlugin()
    {
        // Exactly what PluginService stored before schema 2 (PluginPackageRecord.ManifestJson).
        const string legacyJson = """
            {"PluginId":"spindle-monitor","Name":"Spindle","Version":"1.2.0","Description":"","Entrypoint":"main.py",
             "RuntimeType":"Python","TargetOs":"Any","PayloadHash":"ab","Signature":"cd","SignatureAlgorithm":"RSA-SHA256",
             "IsSigned":true,"CreatedUtc":"2025-03-01T10:00:00+00:00"}
            """;
        var manifest = JsonSerializer.Deserialize<PluginManifest>(legacyJson)!;

        Assert.Equal(0, manifest.ManifestSchemaVersion);
        Assert.Null(manifest.Kind);
        Assert.Null(manifest.Capabilities);
        Assert.Empty(PluginManifestRules.Validate(manifest));

        var normalized = PluginManifestRules.Normalize(manifest);
        Assert.Equal(1, normalized.ManifestSchemaVersion);
        Assert.Equal(PluginKinds.Command, normalized.Kind);
        Assert.Equal(PluginCapabilityNames.LegacyDefaults, normalized.Capabilities);
        Assert.Equal("1.2.0", normalized.Version);
        Assert.True(normalized.IsSigned);
    }

    [Fact]
    public async Task SchemaOneBundle_InstallsAndIsListed_LikeBefore()
    {
        var manager = Manager();
        var result = await manager.InstallPluginAsync(Bundle());

        Assert.True(result.Success, result.Message);
        Assert.False(result.IsSandboxed);
        var descriptor = Assert.Single(manager.GetCatalog());
        Assert.Equal(PluginKinds.Command, descriptor.Manifest.Kind);
        Assert.Null(manager.GetBlockingReason(descriptor));
        Assert.Equal("probe", Assert.Single(manager.GetInstalledPlugins()).PluginId);
    }

    [Fact]
    public void SchemaTwoManifest_RoundTripsThroughJson()
    {
        var manifest = new PluginManifest
        {
            PluginId = "svc",
            Version = "2.1.0-rc.1",
            Entrypoint = "run.sh",
            ManifestSchemaVersion = 2,
            Kind = PluginKinds.Service,
            Capabilities = new() { "plc.read", "fs.read:/var/lib/recipes" },
            MinAgentVersion = "1.5.0",
            Dependencies = new() { new PluginDependency { PluginId = "base", MinVersion = "1.0.0" } },
            Service = new PluginServiceOptions { RestartPolicy = PluginRestartPolicies.Always },
            ConfigurationSchema = new PluginConfigurationSchema
            {
                Properties = new(StringComparer.OrdinalIgnoreCase) { ["rate"] = new PluginConfigurationProperty { Type = "integer", Default = JsonSerializer.SerializeToElement(10) } }
            }
        };

        var back = JsonSerializer.Deserialize<PluginManifest>(JsonSerializer.Serialize(manifest))!;
        Assert.Equal(PluginKinds.Service, back.Kind);
        Assert.Equal(manifest.Capabilities, back.Capabilities);
        Assert.Equal("base", back.Dependencies!.Single().PluginId);
        Assert.Equal(10, back.ConfigurationSchema!.Properties["rate"].Default!.Value.GetInt32());
        Assert.Empty(PluginManifestRules.Validate(back));
    }

    [Theory]
    [InlineData(3, null, null, "newer than this agent")]
    [InlineData(2, "Daemon", null, "Kind 'Daemon' is unknown")]
    [InlineData(2, null, "camera", "Capability 'camera' is unknown")]
    [InlineData(2, null, "secret", "needs a secret name")]
    public void Validate_RejectsUnknownSchemaKindAndCapabilities(int schema, string? kind, string? capability, string expected)
    {
        var manifest = new PluginManifest
        {
            PluginId = "x",
            ManifestSchemaVersion = schema,
            Kind = kind,
            Capabilities = capability == null ? new() : new() { capability }
        };
        Assert.Contains(PluginManifestRules.Validate(manifest), p => p.Contains(expected));
    }

    [Theory]
    [InlineData("1.2.3", "1.2.3", 0)]
    [InlineData("1.2.3", "1.10.0", -1)]
    [InlineData("2.0.0-beta", "2.0.0", -1)]
    [InlineData("v3", "2.9.9", 1)]
    [InlineData("1.0.0+build.5", "1.0.0", 0)]
    public void PluginVersion_ComparesSemantically(string a, string b, int expected)
    {
        Assert.Equal(expected, Math.Sign(PluginVersion.Parse(a).CompareTo(PluginVersion.Parse(b))));
    }

    [Fact]
    public async Task Install_RefusesIncompatibleAgentVersionOs_AndMissingDependencies()
    {
        var manager = Manager(agentVersion: "1.4.0");

        var tooNew = await manager.InstallPluginAsync(Bundle(manifest: new PluginManifest { PluginId = "a", Entrypoint = "main.py", ManifestSchemaVersion = 2, MinAgentVersion = "1.5.0" }));
        Assert.False(tooNew.Success);
        Assert.Contains("Requires agent 1.5.0", tooNew.Message);

        var tooOld = await manager.InstallPluginAsync(Bundle(manifest: new PluginManifest { PluginId = "b", Entrypoint = "main.py", ManifestSchemaVersion = 2, MaxAgentVersion = "1.3.9" }));
        Assert.False(tooOld.Success);

        string otherOs = OperatingSystem.IsWindows() ? "Linux" : "Windows";
        var wrongOs = await manager.InstallPluginAsync(Bundle(manifest: new PluginManifest { PluginId = "c", Entrypoint = "main.py", TargetOs = otherOs }));
        Assert.False(wrongOs.Success);
        Assert.Contains($"Targets {otherOs}", wrongOs.Message);

        var dependent = new PluginManifest { PluginId = "d", Entrypoint = "main.py", ManifestSchemaVersion = 2, Dependencies = new() { new PluginDependency { PluginId = "base", MinVersion = "2.0.0" } } };
        Assert.Contains("not installed", (await manager.InstallPluginAsync(Bundle(manifest: dependent))).Message);
        Assert.True((await manager.InstallPluginAsync(Bundle("base", "1.0.0"))).Success);
        Assert.Contains("2.0.0 or later", (await manager.InstallPluginAsync(Bundle(manifest: dependent))).Message);
        Assert.True((await manager.InstallPluginAsync(Bundle("base", "2.0.0"))).Success);
        Assert.True((await manager.InstallPluginAsync(Bundle(manifest: dependent))).Success);
    }

    [Fact]
    public async Task BuiltInPluginIds_AreReserved()
    {
        var manager = Manager(builtIns: new[] { new FakeBuiltInPlugin("heimdall.test") });
        var result = await manager.InstallPluginAsync(Bundle("heimdall.test"));
        Assert.False(result.Success);
        Assert.Contains("reserved", result.Message);
    }

    // ---------------------------------------------------------------- capability enforcement

    [Fact]
    public async Task Install_RefusesCapabilitiesOutsideThePolicy_PlcWriteNeedsExplicitOptIn()
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = _root }.Trusting());
        var manager = Manager(config);
        var writer = new PluginManifest { PluginId = "writer", Entrypoint = "main.py", ManifestSchemaVersion = 2, Capabilities = new() { "plc.read", "plc.write" } };

        var refused = await manager.InstallPluginAsync(Bundle(manifest: writer));
        Assert.False(refused.Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, refused.ErrorCode);
        Assert.Contains("plc.write", refused.Message);

        config.Config.AllowedPluginCapabilities.Add("plc.write");
        Assert.True((await manager.InstallPluginAsync(Bundle(manifest: writer))).Success);
    }

    [Fact]
    public async Task NarrowedPolicy_BlocksAnInstalledPlugin_AndExecutionIsDenied()
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = _root }.Trusting());
        var manager = Manager(config);
        var net = new PluginManifest { PluginId = "net", Entrypoint = "main.py", ManifestSchemaVersion = 2, Capabilities = new() { "network" } };
        Assert.True((await manager.InstallPluginAsync(Bundle(manifest: net))).Success);

        config.Config.AllowedPluginCapabilities.Remove("network");
        var descriptor = manager.Find("net")!;
        Assert.Contains("no longer allowed", manager.GetBlockingReason(descriptor));

        var run = await manager.ExecutePluginAsync("net");
        Assert.False(run.Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, run.ErrorCode);
    }

    [Fact]
    public async Task DisabledPlugin_IsNotExecuted_AndServicePluginsAreNotExecutable()
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = _root }.Trusting());
        var manager = Manager(config);
        Assert.True((await manager.InstallPluginAsync(Bundle("cmd"))).Success);
        Assert.True((await manager.ConfigureAsync("cmd", enabled: false, configuration: null)).Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, (await manager.ExecutePluginAsync("cmd")).ErrorCode);

        var svc = new PluginManifest { PluginId = "svc", Entrypoint = "main.py", ManifestSchemaVersion = 2, Kind = PluginKinds.Service, Capabilities = new() };
        Assert.True((await manager.InstallPluginAsync(Bundle(manifest: svc))).Success);
        var exec = await manager.ExecutePluginAsync("svc");
        Assert.False(exec.Success);
        Assert.Contains("service plugin", exec.StandardError);
    }

    [Theory]
    [InlineData(new[] { "fs.read" }, "fs.read:/data/x", true)]
    [InlineData(new[] { "fs.read:/data" }, "fs.read:/data/x/y", true)]
    [InlineData(new[] { "fs.read:/data" }, "fs.read:/data/../etc", false)]
    [InlineData(new[] { "fs.read:/data" }, "fs.read:/database", false)]
    [InlineData(new[] { "fs.read:/data" }, "fs.read", false)]
    [InlineData(new[] { "secret:terminal-token" }, "secret:terminal-token", true)]
    [InlineData(new[] { "secret:terminal-token" }, "secret:agent-key", false)]
    [InlineData(new[] { "*" }, "plc.write", true)]
    [InlineData(new[] { "plc.read" }, "plc.write", false)]
    public void CapabilityPolicy_MatchesScopes(string[] grants, string capability, bool expected)
    {
        Assert.Equal(expected, PluginCapabilityPolicy.Covers(grants, capability));
    }

    [Fact]
    public void PluginContext_GatesSecretsProcessesAndPaths()
    {
        string data = Path.Combine(_root, "data");
        var secrets = new EnvironmentPluginSecretProvider(name => name == "HEIMDALL_TERMINAL_TOKEN" ? "tok" : name == "HEIMDALL_AGENT_KEY" ? "agent" : null);
        var context = new PluginContext(new PluginManifest { PluginId = "p" }, new[] { "secret:terminal-token", "fs.read:/opt/recipes" },
            new JsonObject(), data, NullLogger.Instance, secrets, new FakeProcessLauncher());

        Assert.Equal("tok", context.GetSecret("terminal-token"));
        Assert.Throws<PluginCapabilityException>(() => context.GetSecret("agent-key"));
        Assert.Throws<PluginCapabilityException>(() => context.Processes);
        Assert.True(context.MayWrite(Path.Combine(data, "cache.json")));
        Assert.False(context.MayWrite("/opt/recipes/a.txt"));
        if (!OperatingSystem.IsWindows())
        {
            Assert.True(context.MayRead("/opt/recipes/a.txt"));
            Assert.False(context.MayRead("/etc/shadow"));
        }
    }

    [Fact]
    public async Task RemoteConfigUpdate_CannotWidenThePluginCapabilityPolicy()
    {
        var current = new AgentConfig();
        var widened = new AgentConfig();
        widened.AllowedPluginCapabilities.Add("plc.write");
        Assert.Equal(nameof(AgentConfig.AllowedPluginCapabilities), ConfigurationServiceAccessor.Weakens(current, widened));

        var narrowed = new AgentConfig();
        narrowed.AllowedPluginCapabilities.Remove("network");
        Assert.Null(ConfigurationServiceAccessor.Weakens(current, narrowed));
        await Task.CompletedTask;
    }

    // ---------------------------------------------------------------- upgrade / rollback / persistence

    [Fact]
    public async Task Upgrade_KeepsPrevious_DowngradeIsRefused_RollbackSwapsBack()
    {
        var manager = Manager();
        var changed = new List<string>();
        manager.PluginsChanged += (_, id) => changed.Add(id);

        Assert.True((await manager.InstallPluginAsync(Bundle("probe", "1.0.0"))).Success);
        Assert.True((await manager.InstallPluginAsync(Bundle("probe", "1.1.0"))).Success);
        var descriptor = manager.Find("probe")!;
        Assert.Equal("1.1.0", descriptor.Manifest.Version);
        Assert.Equal("1.0.0", descriptor.PreviousVersion);

        var downgrade = await manager.InstallPluginAsync(Bundle("probe", "1.0.5"));
        Assert.False(downgrade.Success);
        Assert.Contains("downgrades are refused", downgrade.Message);

        // Re-installing the same version replaces it and keeps the previous one.
        Assert.True((await manager.InstallPluginAsync(Bundle("probe", "1.1.0"))).Success);
        Assert.Equal("1.0.0", manager.Find("probe")!.PreviousVersion);

        var rollback = await manager.RollbackAsync("probe");
        Assert.True(rollback.Success, rollback.Message);
        Assert.Equal("1.0.0", manager.Find("probe")!.Manifest.Version);
        Assert.Equal("1.1.0", manager.Find("probe")!.PreviousVersion);
        Assert.Equal("print('1.0.0')", manager.Find("probe")!.Bundle!.Files["main.py"]);

        // ... and can be undone.
        Assert.True((await manager.RollbackAsync("probe")).Success);
        Assert.Equal("1.1.0", manager.Find("probe")!.Manifest.Version);
        Assert.All(changed, id => Assert.Equal("probe", id));
        Assert.Equal(5, changed.Count);
    }

    [Fact]
    public async Task Rollback_WithoutPreviousVersion_Fails()
    {
        var manager = Manager();
        Assert.True((await manager.InstallPluginAsync(Bundle())).Success);
        Assert.False((await manager.RollbackAsync("probe")).Success);
        Assert.Equal(ErrorCode.PluginNotFound, (await manager.RollbackAsync("missing")).ErrorCode);
    }

    [Fact]
    public async Task FileStore_PersistsAcrossRestarts_KeepsTwoVersions_AndUninstallRemovesThem()
    {
        string storeDir = Path.Combine(_root, "plugins");
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        var first = Manager(config, new FilePluginStore(storeDir));
        foreach (var version in new[] { "1.0.0", "1.1.0", "1.2.0" })
            Assert.True((await first.InstallPluginAsync(Bundle("probe", version))).Success);

        var versions = Directory.GetFiles(Path.Combine(storeDir, "probe", "versions")).Select(Path.GetFileName).OrderBy(n => n).ToArray();
        Assert.Equal(new[] { "1.1.0.json", "1.2.0.json" }, versions);

        var restarted = Manager(config, new FilePluginStore(storeDir));
        var descriptor = restarted.Find("probe")!;
        Assert.Equal("1.2.0", descriptor.Manifest.Version);
        Assert.Equal("1.1.0", descriptor.PreviousVersion);
        Assert.True((await restarted.RollbackAsync("probe")).Success);

        var again = Manager(config, new FilePluginStore(storeDir));
        Assert.Equal("1.1.0", again.Find("probe")!.Manifest.Version);

        Assert.True(await again.UninstallPluginAsync("probe"));
        Assert.False(Directory.Exists(Path.Combine(storeDir, "probe")));
        Assert.Null(Manager(config, new FilePluginStore(storeDir)).Find("probe"));
    }

    [Fact]
    public async Task RollbackAndUninstall_KeepToTheInstalledId_AndTheStoreLoadsAPluginOnce()
    {
        // Review plugins-15: rollback and uninstall persisted under the caller's spelling of the id, so on Linux a rollback
        // wrote a second store directory and the next start loaded whichever directory came last.
        string storeDir = Path.Combine(_root, "store");
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        var manager = Manager(config, new FilePluginStore(storeDir));
        Assert.True((await manager.InstallPluginAsync(Bundle("probe", "1.0.0"))).Success);
        Assert.True((await manager.InstallPluginAsync(Bundle("probe", "1.1.0"))).Success);

        var rollback = await manager.RollbackAsync("PROBE");
        Assert.True(rollback.Success, rollback.Message);
        Assert.Equal(new[] { "probe" }, Directory.GetDirectories(storeDir).Select(Path.GetFileName));
        Assert.Equal("1.0.0", Manager(config, new FilePluginStore(storeDir)).Find("Probe")!.Manifest.Version);

        // A copy of the plugin's directory, installed earlier: the plugin is loaded once, from the directory installed last.
        string copy = Path.Combine(storeDir, "probe-copy");
        Directory.CreateDirectory(Path.Combine(copy, "versions"));
        foreach (var file in Directory.GetFiles(Path.Combine(storeDir, "probe", "versions"))) File.Copy(file, Path.Combine(copy, "versions", Path.GetFileName(file)));
        var index = JsonNode.Parse(File.ReadAllText(Path.Combine(storeDir, "probe", "plugin.json")))!.AsObject();
        index["CurrentVersion"] = "1.1.0";
        index["PreviousVersion"] = "1.0.0";
        index["InstalledUtc"] = DateTimeOffset.UtcNow.AddDays(-10);
        File.WriteAllText(Path.Combine(copy, "plugin.json"), index.ToJsonString());
        var loaded = Assert.Single(new FilePluginStore(storeDir).LoadAll());
        Assert.Equal("1.0.0", loaded.Current.Manifest.Version);

        // Uninstall, in any spelling, removes every directory of the plugin.
        Assert.True(await Manager(config, new FilePluginStore(storeDir)).UninstallPluginAsync("Probe"));
        Assert.Empty(Directory.GetDirectories(storeDir));
    }

    [Fact]
    public async Task AStoredManifestEditedOnDisk_IsReplacedByTheSignedOne_AtTheNextStart()
    {
        // Review plugins-17: the start-time re-verification checked the signatures but kept the stored (unsigned) manifest.
        string storeDir = Path.Combine(_root, "store");
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Production", AllowUnconfinedPlugins = true, SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        var signed = Bundle(manifest: new PluginManifest
        {
            PluginId = "probe",
            Name = "probe",
            Version = "1.0.0",
            Entrypoint = "main.py",
            ManifestSchemaVersion = 2,
            Capabilities = new List<string> { "plc.read" },
            Confinement = new PluginConfinementOptions { Level = "strict" }
        });
        var installed = await Manager(config, new FilePluginStore(storeDir)).InstallPluginAsync(signed);
        Assert.True(installed.Success, installed.Message);

        // Someone who can write the store widens what the stored copy says the plugin may do.
        string versionFile = Path.Combine(storeDir, "probe", "versions", "1.0.0.json");
        var stored = JsonNode.Parse(File.ReadAllText(versionFile))!.AsObject();
        stored["Manifest"]!["Capabilities"] = new JsonArray("plc.read", "localapi", "network");
        stored["Manifest"]!["Confinement"] = new JsonObject { ["Level"] = "none" };
        stored["Manifest"]!["Kind"] = "Service";
        File.WriteAllText(versionFile, stored.ToJsonString());

        var restarted = Manager(config, new FilePluginStore(storeDir)).Find("probe");
        Assert.NotNull(restarted);
        Assert.Equal(new[] { "plc.read" }, restarted!.Manifest.Capabilities);
        Assert.Equal("strict", restarted.Manifest.Confinement!.Level);
        Assert.Equal(PluginKinds.Command, restarted.Manifest.Kind);
        Assert.True(restarted.IsSigned);
    }

    [Fact]
    public async Task StoredUnsignedPlugins_AreNotLoadedInProduction()
    {
        string storeDir = Path.Combine(_root, "plugins");
        var dev = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = _root });
        var installed = await Manager(dev, new FilePluginStore(storeDir)).InstallPluginAsync(UnsignedBundle());
#if HEIMDALL_DEV
        Assert.True(installed.Success, installed.Message);   // plugin dev mode: dev builds, Development / Test
#else
        Assert.False(installed.Success);                      // release builds have no plugin dev mode
        new FilePluginStore(storeDir).Save(new StoredPlugin("probe", UnsignedBundle(), null, DateTimeOffset.UtcNow));
#endif

        var prod = new InMemoryConfigService(new AgentConfig { Environment = "Production", SandboxesDirectory = _root });
        Assert.Null(Manager(prod, new FilePluginStore(storeDir)).Find("probe"));
        var staging = new InMemoryConfigService(new AgentConfig { Environment = "Staging", SandboxesDirectory = _root });
        Assert.Null(Manager(staging, new FilePluginStore(storeDir)).Find("probe"));   // review plugins-02: Staging is not dev mode
    }

    // ---------------------------------------------------------------- configuration

    [Fact]
    public async Task Configure_ValidatesAgainstTheSchema_MergesValues_AndRedactsSecrets()
    {
        var config = new InMemoryConfigService();
        var plugin = new FakeBuiltInPlugin();
        var manager = Manager(config, builtIns: new[] { plugin });

        var wrongType = await manager.ConfigureAsync("test.service", null, new JsonObject { ["interval"] = "fast" });
        Assert.False(wrongType.Success);
        Assert.Contains("expected integer", wrongType.Message);
        Assert.False((await manager.ConfigureAsync("test.service", null, new JsonObject { ["interval"] = 0 })).Success);
        Assert.False((await manager.ConfigureAsync("test.service", null, new JsonObject { ["unknown"] = 1 })).Success);

        Assert.True((await manager.ConfigureAsync("test.service", true, new JsonObject { ["password"] = "hunter2" })).Success);
        Assert.True((await manager.ConfigureAsync("test.service", null, new JsonObject { ["interval"] = 7 })).Success);
        Assert.True(config.Saves >= 2);

        var descriptor = manager.Find("test.service")!;
        var effective = manager.ResolveConfiguration(descriptor, new List<string>());
        Assert.Equal(7, effective["interval"]!.GetValue<int>());
        Assert.Equal("hunter2", effective["password"]!.GetValue<string>());
        var redacted = PluginManifestRules.Redact(descriptor.Manifest.ConfigurationSchema, effective).ToJsonString();
        Assert.DoesNotContain("hunter2", redacted);
        Assert.Contains("\"password\":\"***\"", redacted);

        // Defaults apply when nothing is configured; null removes a value.
        Assert.True((await manager.ConfigureAsync("test.service", null, new JsonObject { ["interval"] = null })).Success);
        Assert.Equal(5, manager.ResolveConfiguration(descriptor, new List<string>())["interval"]!.GetValue<int>());
    }

    [Fact]
    public async Task BuiltIns_FollowTheirDefaultEnablement()
    {
        var off = new FakeBuiltInPlugin("off.plugin", enabledByDefault: false);
        var on = new FakeBuiltInPlugin("on.plugin", enabledByDefault: true);
        var manager = Manager(builtIns: new IBuiltInPlugin[] { off, on });
        Assert.False(manager.IsEnabled(manager.Find("off.plugin")!));
        Assert.True(manager.IsEnabled(manager.Find("on.plugin")!));
        Assert.True((await manager.ConfigureAsync("off.plugin", true, null)).Success);
        Assert.True(manager.IsEnabled(manager.Find("off.plugin")!));
        Assert.True(manager.Find("on.plugin")!.IsBuiltIn);
    }
}

/// <summary>Reaches the internal remote-update guard of <see cref="ConfigurationService"/>.</summary>
internal static class ConfigurationServiceAccessor
{
    public static string? Weakens(AgentConfig current, AgentConfig candidate) =>
        (string?)typeof(ConfigurationService).GetMethod("WeakensCommandSecurity", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, new object[] { current, candidate });
}
