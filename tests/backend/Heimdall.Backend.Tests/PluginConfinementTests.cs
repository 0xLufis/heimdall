using System.Diagnostics;
using System.Text.Json;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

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

    private static readonly PluginAccount PluginUser = new(PluginConfinementHost.PluginAccountName, 990, 991);
    private static readonly PluginConfinementHost LinuxRoot = new(PluginConfinementHost.Linux, IsRoot: true, HasSystemd: true, SystemdRunPath: "/usr/bin/systemd-run", Account: PluginUser);
    private static readonly PluginConfinementHost LinuxUser = LinuxRoot with { IsRoot = false };
    private static readonly PluginConfinementHost LinuxNoSystemd = LinuxRoot with { HasSystemd = false, SystemdRunPath = null };
    private static readonly PluginConfinementHost Windows = new(PluginConfinementHost.Windows, false, false, null);

    private static PluginManifest Manifest(string? level, params string[] capabilities) => new()
    {
        PluginId = "probe",
        Name = "Probe",
        Version = "1.0.0",
        Entrypoint = "main.py",
        ManifestSchemaVersion = 2,
        Kind = PluginKinds.Service,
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
        Assert.Equal("heimdall-plugin-probe", plan.UnitName);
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

    [Theory]
    [InlineData("standard")]
    [InlineData("strict")]
    public void Linux_ConfinedPlugins_RunAsTheUnprivilegedPluginAccount_WithoutCapabilities(string level)
    {
        // Review plugins-04: 'standard' ran the plugin as root with every capability and no system call filter, so it
        // could remount the protected directories, leave its cgroup's network filter or ask systemd for another unit.
        var plan = Plan(Manifest(level, "plc.read"), LinuxRoot);
        var p = plan.SystemdProperties;
        Assert.Null(plan.Refusal);
        Assert.Equal(PluginUser, plan.RunAs);
        Assert.Contains("User=heimdall-plugin", p);
        Assert.Contains("Group=heimdall-plugin", p);
        Assert.Contains("CapabilityBoundingSet=", p);
        Assert.Contains("NoNewPrivileges=yes", p);
        Assert.Contains("SystemCallArchitectures=native", p);
        Assert.Equal(1, p.Count(x => x.StartsWith("SystemCallFilter=")));
        if (level == "standard")
        {
            string filter = p.Single(x => x.StartsWith("SystemCallFilter="));
            Assert.StartsWith("SystemCallFilter=~", filter);
            foreach (var group in new[] { "@mount", "@privileged", "@module", "@raw-io", "@reboot", "@swap", "@clock", "@debug" }) Assert.Contains(group, filter);
            Assert.Contains("SystemCallErrorNumber=EPERM", p);
        }
        else
        {
            Assert.Contains("SystemCallFilter=@system-service", p);
        }
        Assert.Equal("heimdall-plugin", (string)plan.ToJson()["account"]!);
        Assert.Contains(PluginConfinementSummary.Of(Manifest(level)).Implies, i => i.Contains("unprivileged account 'heimdall-plugin'"));
    }

    [Fact]
    public void Linux_WithoutThePluginAccount_ConfinementIsRefused_UnlessUnconfinedPluginsAreAllowed()
    {
        var noAccount = LinuxRoot with { Account = null };
        var refused = Plan(Manifest("standard", "network"), noAccount);
        Assert.Contains("'heimdall-plugin'", refused.Refusal);
        Assert.Contains("does not exist", refused.Refusal);
        Assert.Empty(refused.SystemdProperties);

        var allowed = Plan(Manifest("standard", "network"), noAccount, allowUnconfined: true);
        Assert.Equal((null, false, true), (allowed.Refusal, allowed.Applied, allowed.UnconfinedByPolicy));
        Assert.Null(allowed.RunAs);
        Assert.Contains(allowed.NotEnforced, n => n.Contains("does not exist"));
    }

    [Fact]
    public void Linux_EachPluginSeesOnlyItsOwnDataDirectory_OfThePluginTree()
    {
        // All plugins share the account, and another plugin's configuration file holds that plugin's secrets.
        foreach (var level in new[] { "standard", "strict" })
        {
            var p = PluginConfinementPlanner.Plan(Manifest(level), LinuxRoot, false, "/opt/heimdall/sandboxes/probe", "/var/lib/heimdall/plugins/probe/data").SystemdProperties;
            Assert.Contains("TemporaryFileSystem=/var/lib/heimdall/plugins:ro", p);
            Assert.Contains("BindPaths=/var/lib/heimdall/plugins/probe/data", p);
            Assert.DoesNotContain(p, x => x == "ReadWritePaths=/var/lib/heimdall/plugins/probe/data");
        }

        Assert.Equal("/var/lib/heimdall/plugins", PluginDirectories.TreeOfDataDirectory("/var/lib/heimdall/plugins/probe/data/"));
        Assert.Null(PluginDirectories.TreeOfDataDirectory("/var/lib/heimdall/plugins/probe"));     // not the layout: left as it is
        Assert.Null(PluginDirectories.TreeOfDataDirectory("/probe/data"));                        // never hide '/'
        Assert.Null(PluginDirectories.TreeOfDataDirectory("/var/lib/../plugins/probe/data"));
        Assert.Null(PluginDirectories.TreeOfDataDirectory("/var/lib/plugins/Not An Id/data"));
        Assert.Null(PluginDirectories.TreeOfDataDirectory(@"C:\ProgramData\Heimdall\state\plugins\probe\data"));
    }

    [Fact]
    public void PluginAccount_IsReadFromTheUserDatabase_AndIsNeverRoot()
    {
        const string passwd = "root:x:0:0:root:/root:/bin/bash\nheimdall-agent:x:989:989::/var/lib/heimdall-agent:/bin/false\nheimdall-plugin:x:990:991:Heimdall agent plugins:/nonexistent:/usr/sbin/nologin\n";
        Assert.Equal(new PluginAccount("heimdall-plugin", 990, 991), PluginConfinementHost.ParsePasswd(passwd, "heimdall-plugin"));
        Assert.Null(PluginConfinementHost.ParsePasswd(passwd, "heimdall"));
        Assert.Null(PluginConfinementHost.ParsePasswd("heimdall-plugin:x:0:0::/:/bin/sh", "heimdall-plugin"));
        Assert.Null(PluginConfinementHost.ParsePasswd("heimdall-plugin:x:abc:1::/:/bin/sh", "heimdall-plugin"));
    }

    [Fact]
    public async Task ProcessRuntime_HandsTheDataDirectoryAndConfigurationToThePluginAccount_BeforeTheStart()
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
        var ownership = new RecordingOwnership();
        var launcher = new FakeProcessLauncher { OnStart = _ => ownership.Events.Add("start") };
        var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, LinuxRoot, ownership, new RecordingUnits());
        var manifest = Manifest("standard", "plc.read") with { Entrypoint = "run.sh" };
        var bundle = new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "sleep 100" } };
        string data = Path.Combine(_root, "state", "plugins", "probe", "data");
        var context = new PluginContext(manifest, new[] { "plc.read" }, new System.Text.Json.Nodes.JsonObject { ["secret"] = "s" }, data, NullLogger.Instance);
        var runtime = new ProcessPluginRuntime(bundle, sandbox, context, launcher);

        using var stop = new CancellationTokenSource();
        var run = runtime.RunAsync(stop.Token);
        await PluginTestDoubles.WaitUntilAsync(() => launcher.Last != null);

        Assert.Equal(new[] { "hand-over", "start" }, ownership.Events);
        var (account, directory, files) = ownership.Calls.Single();
        Assert.Equal(PluginUser, account);
        Assert.Equal(data, directory);
        Assert.Equal(new[] { Path.Combine(data, "config.json") }, files);
        Assert.Contains("User=heimdall-plugin", launcher.Last!.StartInfo.ArgumentList);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task ProcessRuntime_PassesOnlyThePluginSecretsItWasGranted()
    {
        // Security review r9 N2: the scrub list was fixed, so every process plugin inherited every Lua plugin secret
        // (HEIMDALL_PLUGIN_SECRET_*) through systemd-run --setenv. Unique names: the test process's environment is shared.
        string granted = "HEIMDALL_PLUGIN_SECRET_N2_GRANTED_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string other = "HEIMDALL_PLUGIN_SECRET_N2_OTHER_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        string grantedName = granted.Substring(LuaPluginSecretProvider.Prefix.Length).ToLowerInvariant().Replace('_', '-');
        Environment.SetEnvironmentVariable(granted, "granted-value");
        Environment.SetEnvironmentVariable(other, "someone-elses-token");
        try
        {
            var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
            var launcher = new FakeProcessLauncher();
            var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, LinuxRoot, new RecordingOwnership(), new RecordingUnits());
            string capability = "secret:" + grantedName;
            var manifest = Manifest("standard", capability) with { Entrypoint = "run.sh" };
            var bundle = new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "sleep 100" } };
            var context = new PluginContext(manifest, new[] { capability }, new System.Text.Json.Nodes.JsonObject(), Path.Combine(_root, "data"), NullLogger.Instance);
            var runtime = new ProcessPluginRuntime(bundle, sandbox, context, launcher);

            using var stop = new CancellationTokenSource();
            var run = runtime.RunAsync(stop.Token);
            await PluginTestDoubles.WaitUntilAsync(() => launcher.Last != null);

            var started = launcher.Last!.StartInfo;
            Assert.Equal("granted-value", started.Environment[granted]);
            Assert.Contains("--setenv=" + granted, started.ArgumentList);
            Assert.False(started.Environment.ContainsKey(other));
            Assert.DoesNotContain(started.ArgumentList, a => a.Contains(other, StringComparison.Ordinal));
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }
        finally
        {
            Environment.SetEnvironmentVariable(granted, null);
            Environment.SetEnvironmentVariable(other, null);
        }
    }

    [Fact]
    public void StartInfo_NeverCarriesAPluginSecret_AndGrantsNeedAnExplicitName()
    {
        string variable = "HEIMDALL_PLUGIN_SECRET_N2_START_" + Guid.NewGuid().ToString("N").ToUpperInvariant();
        Environment.SetEnvironmentVariable(variable, "value");
        try
        {
            var sandbox = new PluginSandboxService(new InMemoryConfigService(new AgentConfig()), NullLogger<PluginSandboxService>.Instance);
            var startInfo = sandbox.CreateStartInfo(Manifest("standard"), _root, Path.Combine(_root, "main.py"), null);
            Assert.False(startInfo.Environment.ContainsKey(variable));

            var environment = new Dictionary<string, string?>();
            PluginSandboxService.GrantSecrets(environment, new[] { "*", "secret", "secret:../x", "process" }, _ => "leaked");
            Assert.Empty(environment);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Fact]
    public async Task EveryStart_UsesThePluginsOwnUnitName_AndStopsALeftoverOfIt_First()
    {
        // Review main-22: each start had a random unit name, so the unit of an agent that crashed kept running next to
        // the restarted agent's new one.
        Assert.Equal(Plan(Manifest("standard"), LinuxRoot).UnitName, Plan(Manifest("standard"), LinuxRoot).UnitName);
        Assert.Equal("heimdall-plugin-heimdall.kiosk-browser", PluginConfinementPlanner.UnitNameFor("heimdall.kiosk-browser"));

        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
        var units = new RecordingUnits();
        var launcher = new FakeProcessLauncher { OnStart = _ => units.Events.Add("start") };
        var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, LinuxRoot, new RecordingOwnership(), units);
        var manifest = Manifest("standard", "plc.read") with { Entrypoint = "run.sh" };
        var bundle = new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "sleep 100" } };
        var context = new PluginContext(manifest, new[] { "plc.read" }, new System.Text.Json.Nodes.JsonObject(), Path.Combine(_root, "state", "plugins", "probe", "data"), NullLogger.Instance);

        for (int run = 0; run < 2; run++)
        {
            using var stop = new CancellationTokenSource();
            var running = new ProcessPluginRuntime(bundle, sandbox, context, launcher).RunAsync(stop.Token);
            await PluginTestDoubles.WaitUntilAsync(() => launcher.Started.Count == run + 1);
            Assert.Contains("--unit=heimdall-plugin-probe", launcher.Last!.StartInfo.ArgumentList);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        }

        // Before each start a leftover is stopped and waited for; after each run the unit is stopped without waiting.
        Assert.Equal(new[] { "stop heimdall-plugin-probe wait", "start", "stop heimdall-plugin-probe", "stop heimdall-plugin-probe wait", "start", "stop heimdall-plugin-probe" }, units.Events);
    }

    private sealed class RecordingUnits : IPluginUnitControl
    {
        public List<string> Events { get; } = new();
        public void Stop(string unitName, bool wait) => Events.Add($"stop {unitName}{(wait ? " wait" : string.Empty)}");
    }

    [Fact]
    public void UnixOwnership_HandsTheTreeOverOnce_WithoutFollowingLinks()
    {
        if (OperatingSystem.IsWindows()) return;
        // The build machine cannot give files to another account: hand them to the current one, which exercises lchown,
        // the walk and the marker without changing anything.
        var me = new PluginAccount("me", (int)GetUid(), (int)GetGid());
        string data = Path.Combine(_root, "plugins", "probe", "data");
        Directory.CreateDirectory(Path.Combine(data, "cache"));
        File.WriteAllText(Path.Combine(data, "cache", "state.json"), "{}");
        string outside = Path.Combine(_root, "outside.txt");
        File.WriteAllText(outside, "outside");
        File.CreateSymbolicLink(Path.Combine(data, "link"), outside);
        Directory.CreateSymbolicLink(Path.Combine(data, "dirlink"), _root);
        File.WriteAllText(Path.Combine(data, "config.json"), "{}");

        var ownership = new UnixPluginFileOwnership();
        ownership.HandOver(me, data, new[] { Path.Combine(data, "config.json") });

        string marker = Path.Combine(_root, "plugins", "probe", UnixPluginFileOwnership.MarkerFileName);
        Assert.Equal($"{me.Uid}:{me.Gid}", File.ReadAllText(marker));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(data));
        ownership.HandOver(me, data, new[] { Path.Combine(data, "config.json") });   // marker present: no walk, no error
        Assert.Equal("outside", File.ReadAllText(outside));
        Assert.Throws<IOException>(() => ownership.HandOver(me, Path.Combine(data, "dirlink"), Array.Empty<string>()));
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getuid")]
    private static extern uint GetUid();

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "getgid")]
    private static extern uint GetGid();

    private sealed class RecordingOwnership : IPluginFileOwnership
    {
        public List<string> Events { get; } = new();
        public List<(PluginAccount Account, string Directory, string[] Files)> Calls { get; } = new();

        public void HandOver(PluginAccount account, string directory, IReadOnlyList<string> files)
        {
            Events.Add("hand-over");
            Calls.Add((account, directory, files.ToArray()));
        }
    }

    [Fact]
    public void Scopes_SystemdWouldSplitOrInterpret_AreRefused_AndEveryPathIsQuotedOrRefusedInTheUnit()
    {
        // Review plugins-22: scopes went unquoted into systemd path lists, which split on whitespace (BindPaths also on
        // ':'), so "fs.write:/var/lib/collector /etc /usr/lib" made /etc and /usr/lib writable for a 'strict' plugin.
        foreach (var scope in new[] { "fs.write:/var/lib/collector /etc /usr/lib", "fs.write:/home/op/a:/root", "fs.read:/data/\"x\"",
                     "fs.read:/data/%h", "fs.write:/data/a\tb", "fs.read:/data/back\\slash", @"fs.read:C:\Data\a:b" })
        {
            Assert.Contains(PluginManifestRules.Validate(Manifest("strict", scope)), p => p.Contains("cannot pass on as written"));
        }
        Assert.Empty(PluginManifestRules.Validate(Manifest("strict", "fs.write:/data/out", @"fs.read:C:\Recipes", "fs.read:/srv/recipes-2026_v1.0")));

        // The planner on its own (a manifest nobody validated): a space is quoted, so the scope stays one path.
        var spaced = Plan(Manifest("strict", "fs.write:/var/lib/collector /etc /usr/lib"), LinuxRoot).SystemdProperties;
        Assert.Contains("ReadWritePaths=\"/var/lib/collector /etc /usr/lib\"", spaced);
        Assert.DoesNotContain(spaced, p => p is "ReadWritePaths=/etc" or "ReadWritePaths=/usr/lib");
        // A path systemd would read differently is not passed at all: the plugin is refused.
        foreach (var scope in new[] { "fs.write:/home/op/a:/root", "fs.read:/home/op/%h", "fs.write:/data/x\"y" })
        {
            Assert.Contains("cannot pass the path", Plan(Manifest("strict", scope), LinuxRoot).Refusal);
        }
        // The plugin's own directories are quoted as well.
        var own = PluginConfinementPlanner.Plan(Manifest("standard"), LinuxRoot, false, "/opt/Heimdall Agent/sandboxes/probe", "/var/lib/heimdall/plugins/probe/data").SystemdProperties;
        Assert.Contains("ReadOnlyPaths=\"/opt/Heimdall Agent/sandboxes/probe\"", own);
        Assert.Contains("TemporaryFileSystem=/var/lib/heimdall/plugins:ro", own);
    }

    private static IDisposable FailingJobAssignment(int processId, PluginJobLimits limits) =>
        throw new System.ComponentModel.Win32Exception(5, "AssignProcessToJobObject failed.");

    [Fact]
    public async Task AProcessThatCannotBePlacedInItsJobObject_IsKilled_ServicePlugin()
    {
        // Review plugins-08: when the Job object assignment threw after the start, the process kept running outside it.
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
        var launcher = new FakeProcessLauncher();
        var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, Windows, jobAssigner: FailingJobAssignment);
        var manifest = Manifest("standard", "network") with { Entrypoint = "run.sh" };
        var bundle = new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "sleep 100" } };
        var context = new PluginContext(manifest, new[] { "network" }, new System.Text.Json.Nodes.JsonObject(), Path.Combine(_root, "data", "probe", "data"), NullLogger.Instance);

        await Assert.ThrowsAsync<System.ComponentModel.Win32Exception>(() => new ProcessPluginRuntime(bundle, sandbox, context, launcher).RunAsync(CancellationToken.None));

        Assert.True(Assert.Single(launcher.Started).Killed);
    }

    [Fact]
    public async Task AProcessThatCannotBePlacedInItsJobObject_IsKilled_CommandPlugin()
    {
        if (OperatingSystem.IsWindows()) return; // the entrypoint is a shell script
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
        var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, Windows, jobAssigner: FailingJobAssignment);
        var manifest = Manifest("standard", "network") with { Entrypoint = "run.sh", Kind = PluginKinds.Command, IsSigned = true };
        var bundle = new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "echo $$ > pid.txt; sleep 60" } };

        var result = await sandbox.ExecuteSandboxedAsync(bundle);

        Assert.False(result.Success);
        Assert.Contains("AssignProcessToJobObject", result.StandardError);
        string pidFile = Path.Combine(sandbox.GetSandboxDirectory("probe"), "pid.txt");
        if (File.Exists(pidFile) && int.TryParse(File.ReadAllText(pidFile).Trim(), out int pid))
            await PluginTestDoubles.WaitUntilAsync(() => !Directory.Exists($"/proc/{pid}") || File.ReadAllText($"/proc/{pid}/stat").Contains(") Z "), because: "the shell is killed");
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
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        // A host that cannot confine (not root), whatever machine the test runs on.
        var sandbox = new PluginSandboxService(config, NullLogger<PluginSandboxService>.Instance, LinuxUser);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance), NullLogger<PluginManager>.Instance);
        var bundle = TestPluginSigning.Sign(new PluginPackageBundle
        {
            Manifest = new PluginManifest { PluginId = "probe", Name = "probe", Version = "1.0.0", Entrypoint = "main.py", RuntimeType = "Python", IsSigned = true },
            Files = new Dictionary<string, string> { ["main.py"] = "print('ran')" }
        });

        var refused = await manager.InstallPluginAsync(bundle);
        Assert.False(refused.Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, refused.ErrorCode);
        Assert.Contains("Confinement:", refused.Message);
        var direct = await sandbox.ExecuteSandboxedAsync(bundle);
        Assert.Equal((false, ErrorCode.PluginExecutionDenied, false), (direct.Success, direct.ErrorCode, direct.IsSandboxed));
        Assert.Contains("needs the agent to run as root", direct.StandardError);

        var unconfined = TestPluginSigning.Sign(bundle with { Manifest = bundle.Manifest with { Confinement = new PluginConfinementOptions { Level = "none" } } });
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
                PluginId = "recipe-sync",
                Name = "Recipe sync",
                Version = "1.0.0",
                Entrypoint = "main.py",
                ManifestSchemaVersion = 2,
                Capabilities = new List<string> { "localapi", "fs.write:/data/recipes" },
                Confinement = new PluginConfinementOptions { Level = "strict" }
            },
            Files = new Dictionary<string, string> { ["main.py"] = "print('x')" }
        };
        var controller = new Heimdall.Backend.Api.Controllers.V1.PluginController(null!, null!, null!);
        var body = new Heimdall.Backend.Api.Controllers.V1.PluginController.InspectPluginDto(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(package)));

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
            new Heimdall.Backend.Api.Controllers.V1.PluginController.InspectPluginDto(Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(unknown)))));
        using var shownJson = JsonDocument.Parse(JsonSerializer.Serialize(shown.Value));
        Assert.Contains("Confinement.Level 'open' is unknown", shownJson.RootElement.GetProperty("Problems")[0].GetString());
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(controller.InspectPlugin(new Heimdall.Backend.Api.Controllers.V1.PluginController.InspectPluginDto("not base64!")));
    }
}
