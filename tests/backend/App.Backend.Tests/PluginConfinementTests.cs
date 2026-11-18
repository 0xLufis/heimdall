using System.Diagnostics;
using System.Text.Json;
using App.Agent.Daemon;
using App.Agent.Daemon.Extensions;
using App.Agent.Daemon.Infrastructure.Plugins;
using App.Contracts.Errors;
using App.Contracts.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Owner decision 2026-11-16: the OS confinement of a process plugin depends on the plugin and is declared in its
/// signed manifest. Parsing and validation of the field, the settings each level and capability produce on Linux
/// (systemd-run) and Windows (Job object), fail-closed behaviour and the agent's opt-in for unconfined plugins.
/// What is verified here is the plan and the command line: no confined process is started (the build machine has
/// no root), and the Windows Job object code is not executed.
/// </summary>
public class PluginConfinementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_confinement_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirectory.TryDelete(_root);

    private static readonly PluginConfinementHost LinuxRoot = new(PluginConfinementHost.Linux, IsRoot: true, HasSystemd: true, SystemdRunPath: "/usr/bin/systemd-run");
    private static readonly PluginConfinementHost LinuxUser = LinuxRoot with { IsRoot = false };
    private static readonly PluginConfinementHost LinuxNoSystemd = LinuxRoot with { HasSystemd = false, SystemdRunPath = null };
    private static readonly PluginConfinementHost Windows = new(PluginConfinementHost.Windows, false, false, null);

    private static PluginManifest Manifest(string? level, params string[] capabilities) => new()
    {
        PluginId = "probe", Name = "Probe", Version = "1.0.0", Entrypoint = "main.py", ManifestSchemaVersion = 2, Kind = PluginKinds.Service,
        Capabilities = capabilities.ToList(),
        Confinement = level == null ? null : new PluginConfinementOptions { Level = level }
    };

    private static PluginConfinementPlan Plan(PluginManifest manifest, PluginConfinementHost host, bool allowUnconfined = false) =>
        PluginConfinementPlanner.Plan(manifest, host, allowUnconfined, "/opt/heimdall/sandboxes/probe", "/var/lib/heimdall/plugins/probe");

    // ------------------------------------------------------------------ manifest

    [Fact]
    public void Manifest_ParsesTheField_AndAMissingOneIsTheConfinedDefault()
    {
        var declared = JsonSerializer.Deserialize<PluginManifest>("""{"PluginId":"p","Version":"1.0.0","ManifestSchemaVersion":2,"Confinement":{"Level":"Strict"}}""")!;
        Assert.Equal("Strict", declared.Confinement!.Level);
        Assert.Equal(PluginConfinementLevels.Strict, PluginConfinementLevels.Effective(declared));
        Assert.Empty(PluginManifestRules.Validate(declared));

        // A schema-2 manifest from before the field, and a schema-1 one: confined, never "none".
        foreach (var json in new[] { """{"PluginId":"p","Version":"1.0.0","ManifestSchemaVersion":2}""", """{"PluginId":"p","Version":"1.0.0"}""" })
        {
            var older = JsonSerializer.Deserialize<PluginManifest>(json)!;
            Assert.Null(older.Confinement);
            Assert.Equal(PluginConfinementLevels.Standard, PluginConfinementLevels.Effective(older));
            Assert.Equal(PluginConfinementLevels.Standard, PluginManifestRules.Normalize(older).Confinement!.Level);
            Assert.Empty(PluginManifestRules.Validate(older));
        }
        Assert.Equal(PluginConfinementLevels.Standard, PluginConfinementLevels.Default);
        Assert.Equal(PluginManifestRules.CurrentSchemaVersion, 2); // the field extends schema 2; older agents ignore it
    }

    [Fact]
    public void Validation_RefusesUnknownLevels_AndFileSystemScopesThatCannotBeConfinedTo()
    {
        Assert.Contains(PluginManifestRules.Validate(Manifest("paranoid")), p => p.Contains("Confinement.Level 'paranoid' is unknown"));
        Assert.Empty(PluginManifestRules.Validate(Manifest("NONE")));
        Assert.Empty(PluginManifestRules.Validate(Manifest("strict", "fs.read:/data/recipes", @"fs.write:C:\Recipes\out", "fs.read")));
        Assert.Contains(PluginManifestRules.Validate(Manifest("strict", "fs.write:recipes/out")), p => p.Contains("absolute path"));
        Assert.Contains(PluginManifestRules.Validate(Manifest(null, "fs.read:/data/../etc/shadow")), p => p.Contains("without '..'"));
        // Unconfined plugins are not held to it: nothing is derived from their scopes.
        Assert.Empty(PluginManifestRules.Validate(Manifest("none", "fs.write:recipes/out")));
    }

    [Fact]
    public void Summary_SaysWhatTheLevelAndCapabilitiesImply_ForAReviewer()
    {
        var strict = PluginConfinementSummary.Of(Manifest("strict", "network.loopback", "fs.read:/data/recipes", "fs.write:/data/out"));
        Assert.Equal(("strict", true, "loopback", false, false), (strict.Level, strict.Declared, strict.Network, strict.MayStartProcesses, strict.MayShowWindows));
        Assert.Equal(new[] { "/data/recipes" }, strict.ReadOnlyPaths);
        Assert.Equal(new[] { "/data/out" }, strict.WritablePaths);
        Assert.Contains(strict.Implies, i => i.Contains("read-only except the plugin's own directories and /data/out"));
        Assert.Contains(strict.Implies, i => i == "May not start further processes.");

        var legacy = PluginConfinementSummary.Of(new PluginManifest { PluginId = "old", Version = "1.0.0" });
        Assert.Equal(("standard", false, "unrestricted", true), (legacy.Level, legacy.Declared, legacy.Network, legacy.MayStartProcesses));
        Assert.Equal(new[] { "*" }, legacy.WritablePaths);

        Assert.Equal("none", PluginConfinementSummary.Of(Manifest("standard", "plc.read")).Network);
        Assert.Equal("loopback", PluginConfinementSummary.Of(Manifest("standard", "localapi")).Network);   // the local API is a loopback service
        Assert.Contains(PluginConfinementSummary.Of(Manifest("none", "network")).Implies, i => i.Contains("No OS confinement"));
    }

    // ------------------------------------------------------------------ Linux

    [Fact]
    public void Linux_Standard_ProtectsTheSystemAndHomes_AndDeniesTheNetworkWithoutTheCapability()
    {
        var plan = Plan(Manifest(null, "plc.read"), LinuxRoot);
        Assert.Equal(("standard", "systemd-run", true, false), (plan.Level, plan.Mechanism, plan.Applied, plan.UnconfinedByPolicy));
        Assert.Null(plan.Refusal);
        foreach (var expected in new[] { "NoNewPrivileges=yes", "PrivateTmp=yes", "ProtectSystem=full", "ProtectHome=read-only", "IPAddressDeny=any", "RestrictAddressFamilies=AF_UNIX" })
        {
            Assert.Contains(expected, plan.SystemdProperties);
        }
        Assert.DoesNotContain(plan.SystemdProperties, p => p.StartsWith("IPAddressAllow") || p.StartsWith("PrivateDevices") || p == "ProtectSystem=strict");
        Assert.StartsWith("heimdall-plugin-probe-", plan.UnitName);
    }

    [Fact]
    public void Linux_Network_FollowsTheCapabilities()
    {
        var open = Plan(Manifest("standard", "network"), LinuxRoot).SystemdProperties;
        Assert.DoesNotContain(open, p => p.StartsWith("IPAddress") || p.StartsWith("RestrictAddressFamilies") || p.StartsWith("PrivateNetwork"));

        foreach (var capability in new[] { "network.loopback", "localapi" })
        {
            var loopback = Plan(Manifest("standard", capability), LinuxRoot).SystemdProperties;
            Assert.Contains("IPAddressDeny=any", loopback);
            Assert.Contains("IPAddressAllow=localhost", loopback);
        }

        var strictNone = Plan(Manifest("strict"), LinuxRoot).SystemdProperties;
        Assert.Contains("PrivateNetwork=yes", strictNone);
        var strictLoopback = Plan(Manifest("strict", "network.loopback"), LinuxRoot).SystemdProperties;
        Assert.Contains("RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6", strictLoopback);
        Assert.DoesNotContain("PrivateNetwork=yes", strictLoopback);
    }

    [Fact]
    public void Linux_Strict_MakesTheFileSystemReadOnly_ExceptThePluginsDirectoriesAndDeclaredPaths()
    {
        var plan = Plan(Manifest("strict", "fs.read:/data/recipes", "fs.read:/home/operator/recipes", "fs.write:/data/out", "fs.write:/home/operator/out"), LinuxRoot);
        var p = plan.SystemdProperties;
        Assert.Contains("ProtectSystem=strict", p);
        // The data directory is the plugin's; the staged code in the sandbox is read-only for it (review plugins-03).
        Assert.Equal(new[] { "/var/lib/heimdall/plugins/probe", "/data/out", "/home/operator/out" },
            p.Where(x => x.StartsWith("ReadWritePaths=")).Select(x => x["ReadWritePaths=".Length..]));
        Assert.Contains("ReadOnlyPaths=/opt/heimdall/sandboxes/probe", p);
        Assert.Contains("ProtectHome=tmpfs", p);
        Assert.Contains("BindReadOnlyPaths=/home/operator/recipes", p);
        Assert.Contains("BindPaths=/home/operator/out", p);
        Assert.DoesNotContain(p, x => x.Contains("/data/recipes"));       // readable anyway: only writes and homes need a path
        foreach (var expected in new[] { "PrivateDevices=yes", "CapabilityBoundingSet=", "RestrictNamespaces=yes", "SystemCallFilter=@system-service", "NoNewPrivileges=yes" })
        {
            Assert.Contains(expected, p);
        }
        Assert.Contains(plan.NotEnforced, n => n.Contains("further processes"));
        Assert.Empty(Plan(Manifest("strict", "process"), LinuxRoot).NotEnforced);

        // An unscoped fs.write means "anywhere the account may write": the system directories stay read-only, homes visible.
        var anywhere = Plan(Manifest("strict", "fs.write"), LinuxRoot).SystemdProperties;
        Assert.Contains("ProtectSystem=full", anywhere);
        Assert.Contains("ProtectHome=read-only", anywhere);
        // Windows paths in a manifest for both systems are not passed to systemd.
        Assert.DoesNotContain(Plan(Manifest("strict", @"fs.write:C:\Recipes"), LinuxRoot).SystemdProperties, x => x.Contains("Recipes"));
    }

    [Fact]
    public void Linux_TheStagedSandbox_IsReadOnlyForThePlugin_AtEveryLevel()
    {
        // Review plugins-03: the agent rewrites the sandbox with its own privileges, so the plugin must not be able to leave
        // links there. Its writable directory is the data directory.
        foreach (var level in new[] { "standard", "strict" })
        {
            var p = Plan(Manifest(level, "fs.write:/data/out"), LinuxRoot).SystemdProperties;
            Assert.Contains("ReadOnlyPaths=/opt/heimdall/sandboxes/probe", p);
            Assert.DoesNotContain(p, x => x.StartsWith("ReadWritePaths=/opt/heimdall/sandboxes") || x.StartsWith("BindPaths=/opt/heimdall/sandboxes"));
        }

        // A sandbox below a home that 'strict' hides is bound back in read-only.
        var home = PluginConfinementPlanner.Plan(Manifest("strict"), LinuxRoot, false, "/home/agent/sandboxes/probe", "/home/agent/state/probe");
        Assert.Contains("BindReadOnlyPaths=/home/agent/sandboxes/probe", home.SystemdProperties);
        Assert.Contains("BindPaths=/home/agent/state/probe", home.SystemdProperties);
        Assert.DoesNotContain(home.SystemdProperties, x => x == "BindPaths=/home/agent/sandboxes/probe" || x == "ReadOnlyPaths=/home/agent/sandboxes/probe");
    }

    [Fact]
    public void Linux_SystemdRunCommandLine_CarriesThePropertiesAndPassesTheEnvironmentByName()
    {
        var start = new ProcessStartInfo { FileName = "python3", WorkingDirectory = "/opt/heimdall/sandboxes/probe", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("/opt/heimdall/sandboxes/probe/main.py");
        start.Environment.Clear();
        start.Environment["HEIMDALL_PLUGIN_ID"] = "probe";
        start.Environment["HEIMDALL_EXTENSION_KEY"] = "s3cret-key";
        var confiner = new PluginConfiner(() => false, LinuxRoot);

        var confinement = confiner.Confine(Manifest("strict", "localapi"), start, "/opt/heimdall/sandboxes/probe", "/var/lib/heimdall/plugins/probe");
        var args = confinement.StartInfo.ArgumentList.ToList();
        Assert.Equal("/usr/bin/systemd-run", confinement.StartInfo.FileName);
        Assert.Equal(new[] { "--quiet", "--collect", "--wait", "--pipe", "--service-type=exec" }, args.Take(5));
        Assert.Contains($"--unit={confinement.Plan.UnitName}", args);
        Assert.Contains("--working-directory=/opt/heimdall/sandboxes/probe", args);
        foreach (var property in confinement.Plan.SystemdProperties)
        {
            var at = args.IndexOf(property);
            Assert.True(at > 0 && args[at - 1] == "-p", property);
        }
        // The key travels in the environment of systemd-run, never on its command line.
        Assert.Contains("--setenv=HEIMDALL_EXTENSION_KEY", args);
        Assert.DoesNotContain(args, a => a.Contains("s3cret-key"));
        Assert.Equal("s3cret-key", confinement.StartInfo.Environment["HEIMDALL_EXTENSION_KEY"]);
        Assert.Equal(new[] { "--", "python3", "/opt/heimdall/sandboxes/probe/main.py" }, args.Skip(args.IndexOf("--")));
        Assert.True(confinement.StartInfo.RedirectStandardOutput);
    }

    [Fact]
    public void Linux_FailsClosed_WhereTheConfinementCannotBeApplied_UnlessTheAgentAllowsUnconfinedPlugins()
    {
        var notRoot = Plan(Manifest("standard", "network"), LinuxUser);
        Assert.Contains("needs the agent to run as root", notRoot.Refusal);
        Assert.False(notRoot.Applied);
        Assert.Contains("needs systemd-run", Plan(Manifest("strict"), LinuxNoSystemd).Refusal);
        Assert.Contains("not implemented for FreeBSD", Plan(Manifest(null), new PluginConfinementHost("FreeBSD", true, false, null)).Refusal);

        var allowed = Plan(Manifest("standard", "network"), LinuxUser, allowUnconfined: true);
        Assert.Null(allowed.Refusal);
        Assert.Equal((false, true, "none"), (allowed.Applied, allowed.UnconfinedByPolicy, allowed.Mechanism));
        Assert.Empty(allowed.SystemdProperties);
        Assert.Contains(allowed.NotEnforced, n => n.Contains("run as root"));
        // The start info is left alone: nothing pretends to confine.
        var start = new ProcessStartInfo { FileName = "python3" };
        Assert.Same(start, new PluginConfiner(() => true, LinuxUser).Confine(Manifest("standard"), start, "/s", null).StartInfo);
    }

    [Fact]
    public void None_NeedsTheAgentsOwnOptIn_WhateverTheHostCouldDo()
    {
        foreach (var host in new[] { LinuxRoot, LinuxUser, Windows })
        {
            var refused = Plan(Manifest("none", "network"), host);
            Assert.Contains("AllowUnconfinedPlugins is off", refused.Refusal);
            var allowed = Plan(Manifest("none", "network"), host, allowUnconfined: true);
            Assert.Equal((null, false, true, "none"), (allowed.Refusal, allowed.Applied, allowed.UnconfinedByPolicy, allowed.Mechanism));
        }
    }

    // ------------------------------------------------------------------ Windows

    [Fact]
    public void Windows_JobObject_AppliesWhatItCan_AndRefusesWhatOnlyAnAccountOrAppContainerCould()
    {
        // 'standard' with unrestricted network: the Job object is the whole confinement.
        var standard = Plan(Manifest("standard", "network"), Windows);
        Assert.Equal(("job-object", true, null), (standard.Mechanism, standard.Applied, standard.Refusal));
        Assert.Equal(new PluginJobLimits(KillOnJobClose: true, ActiveProcessLimit: null, DieOnUnhandledException: true, RestrictUi: false), standard.Job);

        // A network limit or 'strict' needs more than a Job object: refused, and the reason names what is missing.
        var loopback = Plan(Manifest("standard", "localapi"), Windows);
        Assert.Contains("cannot be applied on Windows yet", loopback.Refusal);
        Assert.Contains("AppContainer", loopback.Refusal);
        var strict = Plan(Manifest("strict", "network"), Windows);
        Assert.Contains("low-privilege account with ACLs", strict.Refusal);

        // With the agent's opt-in the Job object is still used, and the status says what is not enforced.
        var allowed = Plan(Manifest("strict", "network.loopback"), Windows, allowUnconfined: true);
        Assert.Equal((null, false, true, "job-object"), (allowed.Refusal, allowed.Applied, allowed.UnconfinedByPolicy, allowed.Mechanism));
        Assert.Equal(new PluginJobLimits(true, 1, true, true), allowed.Job);
        Assert.Equal(3, allowed.NotEnforced.Count);
        Assert.Null(Plan(Manifest("strict", "network", "process", "display"), Windows, allowUnconfined: true).Job!.ActiveProcessLimit);
        Assert.False(Plan(Manifest("strict", "network", "display"), Windows, allowUnconfined: true).Job!.RestrictUi);
    }

    // ------------------------------------------------------------------ agent

    [Fact]
    public void Status_ReportsTheAppliedConfinement()
    {
        var json = Plan(Manifest("standard", "localapi"), LinuxRoot).ToJson();
        Assert.Equal("standard", (string)json["level"]!);
        Assert.Equal("systemd-run", (string)json["mechanism"]!);
        Assert.True((bool)json["applied"]!);
        Assert.Contains("IPAddressAllow=localhost", json["properties"]!.AsArray().Select(p => (string)p!));

        var refused = Plan(Manifest("strict"), Windows).ToJson();
        Assert.False((bool)refused["applied"]!);
        Assert.Contains("cannot be applied", (string)refused["refusal"]!);
        Assert.NotNull(refused["job"]);
    }

    [Fact]
    public async Task Agent_DoesNotInstallOrRunAPlugin_ItCannotConfine_UntilThePolicyAllowsIt()
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
        // A host that cannot confine (not root), whatever machine the test runs on.
        var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, LinuxUser);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance), NullLogger<PluginManager>.Instance);
        var bundle = new PluginPackageBundle
        {
            Manifest = new PluginManifest { PluginId = "probe", Name = "probe", Version = "1.0.0", Entrypoint = "main.py", RuntimeType = "Python" },
            Files = new Dictionary<string, string> { ["main.py"] = "print('ran')" }
        };

        var refused = await manager.InstallPluginAsync(bundle);
        Assert.False(refused.Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, refused.ErrorCode);
        Assert.Contains("Confinement:", refused.Message);
        var direct = await sandbox.ExecuteSandboxedAsync(bundle);
        Assert.Equal((false, ErrorCode.PluginExecutionDenied, false), (direct.Success, direct.ErrorCode, direct.IsSandboxed));
        Assert.Contains("needs the agent to run as root", direct.StandardError);

        var unconfined = bundle with { Manifest = bundle.Manifest with { Confinement = new PluginConfinementOptions { Level = "none" } } };
        Assert.Contains("declares confinement 'none'", (await manager.InstallPluginAsync(unconfined)).Message);

        config.Config.AllowUnconfinedPlugins = true;
        Assert.True((await manager.InstallPluginAsync(bundle)).Success);
        Assert.True(sandbox.PlanConfinement(bundle.Manifest).UnconfinedByPolicy);
    }

    [Fact]
    public void ARemoteConfigurationUpdate_CannotAllowUnconfinedPlugins()
    {
        static string? Weakens(AgentConfig current, AgentConfig candidate) =>
            (string?)typeof(ConfigurationService).GetMethod("WeakensCommandSecurity", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(null, new object[] { current, candidate });
        Assert.False(new AgentConfig().AllowUnconfinedPlugins);
        Assert.Equal(nameof(AgentConfig.AllowUnconfinedPlugins), Weakens(new AgentConfig(), new AgentConfig { AllowUnconfinedPlugins = true }));
        Assert.Null(Weakens(new AgentConfig { AllowUnconfinedPlugins = true }, new AgentConfig()));
    }
}

/// <summary>The backend shows a package's declared confinement before it is countersigned.</summary>
public class PluginConfinementReviewTests
{
    [Fact]
    public void Inspect_ShowsTheManifestProblemsCapabilitiesAndConfinement_WithoutRegistering()
    {
        var package = new PluginPackageFile
        {
            Manifest = new PluginManifest
            {
                PluginId = "recipe-sync", Name = "Recipe sync", Version = "1.0.0", Entrypoint = "main.py", ManifestSchemaVersion = 2,
                Capabilities = new List<string> { "localapi", "fs.write:/data/recipes" },
                Confinement = new PluginConfinementOptions { Level = "strict" }
            },
            Files = new Dictionary<string, string> { ["main.py"] = "print('x')" }
        };
        var controller = new App.Backend.Api.Controllers.V1.PluginController(null!, null!, null!);
        var body = new App.Backend.Api.Controllers.V1.PluginController.InspectPluginDto(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(package)));

        var ok = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.InspectPlugin(body));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var confinement = json.RootElement.GetProperty("Confinement");
        Assert.Equal("strict", confinement.GetProperty("Level").GetString());
        Assert.True(confinement.GetProperty("Declared").GetBoolean());
        Assert.Equal("loopback", confinement.GetProperty("Network").GetString());
        Assert.Equal("/data/recipes", confinement.GetProperty("WritablePaths")[0].GetString());
        Assert.Equal(0, json.RootElement.GetProperty("Problems").GetArrayLength());
        Assert.Equal("main.py", json.RootElement.GetProperty("Files")[0].GetString());

        // A package that declares an unknown level is shown with the problem; one that is not a package is a 400.
        var unknown = package with { Manifest = package.Manifest with { Confinement = new PluginConfinementOptions { Level = "open" } } };
        var shown = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(controller.InspectPlugin(
            new App.Backend.Api.Controllers.V1.PluginController.InspectPluginDto(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(unknown)))));
        using var shownJson = JsonDocument.Parse(JsonSerializer.Serialize(shown.Value));
        Assert.Contains("Confinement.Level 'open' is unknown", shownJson.RootElement.GetProperty("Problems")[0].GetString());
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(controller.InspectPlugin(new App.Backend.Api.Controllers.V1.PluginController.InspectPluginDto("not base64!")));
    }
}
