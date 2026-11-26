using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Heimdall.Backend.Tests.PluginTestDoubles;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The edge agent's Lua plugin runtime (docs/api/LUA_AGENT_API.md): manifest rules, the sandbox, the capability gate of
/// every API table, budgets, the service lifecycle, kv and fs bounds, http, and that process plugins are unaffected.
/// </summary>
public class LuaAgentPluginTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_lua_plugin_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirectory.TryDelete(_root);

    // ---------------------------------------------------------------- helpers

    private static PluginManifest LuaManifest(string id = "lua-test", string kind = PluginKinds.Command, IEnumerable<string>? capabilities = null,
        PluginLuaOptions? lua = null, PluginConfigurationSchema? schema = null) => new()
        {
            PluginId = id,
            Name = id,
            Version = "1.0.0",
            Entrypoint = "main.lua",
            RuntimeType = "Lua",
            ManifestSchemaVersion = 2,
            Kind = kind,
            Capabilities = (capabilities ?? Array.Empty<string>()).ToList(),
            Lua = lua,
            ConfigurationSchema = schema,
            IsSigned = true
        };

    private static PluginPackageBundle Bundle(PluginManifest manifest, string main, Dictionary<string, string>? more = null)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["main.lua"] = main };
        foreach (var (k, v) in more ?? new()) files[k] = v;
        return new PluginPackageBundle { Manifest = manifest, Files = files };
    }

    private sealed class Rig
    {
        public required InMemoryConfigService Config { get; init; }
        public required ExtensionRegistry Registry { get; init; }
        public required FakePlcHost Plc { get; init; }
        public required FakePlcWriteAudit Audit { get; init; }
        public required LuaPluginServices Services { get; init; }
        public required LuaPluginEngine Engine { get; init; }
        public required string DataRoot { get; init; }
    }

    private Rig NewRig(Action<AgentConfig>? configure = null, Func<bool, System.Net.Http.HttpMessageHandler>? http = null, IReadOnlyList<string>? protectedDirs = null,
        TimeProvider? time = null, bool audit = true, Func<string, string?>? environment = null, Microsoft.Extensions.Logging.ILoggerFactory? loggers = null)
    {
        var agentConfig = new AgentConfig { Environment = "Production", SandboxesDirectory = Path.Combine(_root, "sb"), PluginExecutionTimeoutSeconds = 5 }.Trusting();
        agentConfig.AllowedPluginCapabilities = new List<string> { "*" };
        configure?.Invoke(agentConfig);
        var config = new InMemoryConfigService(agentConfig);
        var registry = new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance);
        var plc = new FakePlcHost();
        var auditLog = new FakePlcWriteAudit();
        var services = new LuaPluginServices(config)
        {
            Plc = plc,
            PlcWriteAudit = audit ? auditLog : null,
            Time = time ?? TimeProvider.System,
            Extensions = registry,
            MachineIdentifier = () => "machine-42",
            HttpHandlerFactory = http,
            ProtectedDirectories = protectedDirs ?? Array.Empty<string>(),
            Secrets = new LuaPluginSecretProvider(environment)
        };
        string dataRoot = Path.Combine(_root, "plugins");
        return new Rig
        {
            Config = config,
            Registry = registry,
            Plc = plc,
            Audit = auditLog,
            Services = services,
            DataRoot = dataRoot,
            Engine = new LuaPluginEngine(services, dataRoot, loggers ?? NullLoggerFactory.Instance)
        };
    }

    private static Task<PluginExecutionResult> Run(Rig rig, string main, IEnumerable<string>? capabilities = null, PluginConfigurationSchema? schema = null,
        JsonObject? configuration = null, string[]? args = null, Dictionary<string, string>? files = null) =>
        rig.Engine.ExecuteCommandAsync(Bundle(LuaManifest(capabilities: capabilities, schema: schema), main, files), configuration ?? new JsonObject(), args);

    private static JsonNode? ReturnedJson(PluginExecutionResult result)
    {
        Assert.True(result.Success, result.StandardError);
        string last = result.StandardOutput.Split('\n').Last();
        return JsonNode.Parse(last);
    }

    // ---------------------------------------------------------------- manifest

    [Fact]
    public void LuaManifests_AreValidated_AndProcessManifestsKeepTheirMeaning()
    {
        Assert.Empty(PluginManifestRules.Validate(LuaManifest(capabilities: new[] { "plc.read", "localapi", "fs.read:/var/lib/recipes" })));
        Assert.True(PluginRuntimes.IsLua(LuaManifest()));
        Assert.Equal(PluginRuntimes.Lua, PluginRuntimes.Of(LuaManifest()));

        Assert.Contains(PluginManifestRules.Validate(LuaManifest() with { Entrypoint = "run.sh" }), p => p.Contains(".lua", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest() with { Entrypoint = "../other/main.lua" }), p => p.Contains("relative", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest() with { Entrypoint = "/etc/main.lua" }), p => p.Contains("relative", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest(capabilities: new[] { "process" })), p => p.Contains("no use in a Lua plugin", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest(capabilities: new[] { "display" })), p => p.Contains("no use in a Lua plugin", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest(lua: new PluginLuaOptions { TickIntervalMs = 5 })), p => p.Contains("TickIntervalMs", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest(lua: new PluginLuaOptions { CallBudgetMs = 60_000 })), p => p.Contains("CallBudgetMs", StringComparison.Ordinal));
        Assert.Contains(PluginManifestRules.Validate(LuaManifest(lua: new PluginLuaOptions { MemoryMb = 1024 })), p => p.Contains("MemoryMb", StringComparison.Ordinal));
        // File scopes are checked by the Lua runtime at every level, so a relative scope is refused even with level none.
        Assert.Contains(PluginManifestRules.Validate(LuaManifest(capabilities: new[] { "fs.read:recipes" }) with { Confinement = new PluginConfinementOptions { Level = "none" } }),
            p => p.Contains("absolute path", StringComparison.Ordinal));

        // Every other runtime type is a process plugin, unchanged (a schema-1 manifest, a process plugin with 'process').
        var process = new PluginManifest { PluginId = "proc", Version = "1.0.0", Entrypoint = "run.sh", RuntimeType = "Shell", ManifestSchemaVersion = 2, Capabilities = new() { "process", "network" } };
        Assert.Empty(PluginManifestRules.Validate(process));
        Assert.False(PluginRuntimes.IsLua(process));
        Assert.Equal(PluginRuntimes.Process, PluginRuntimes.Of(new PluginManifest { PluginId = "old", Entrypoint = "main.py" }));

        var summary = PluginConfinementSummary.Of(LuaManifest(capabilities: new[] { "network.loopback", "fs.read" }));
        Assert.Equal("loopback", summary.Network);
        Assert.Empty(summary.ReadOnlyPaths);   // an unscoped fs.read grants a Lua plugin nothing beyond its data directory
        Assert.Contains(summary.Implies, line => line.StartsWith("Lua plugin", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSampleManifest_IsAValidLuaServiceManifest()
    {
        var manifest = SampleManifest();
        Assert.Empty(PluginManifestRules.Validate(manifest));
        Assert.True(PluginRuntimes.IsLua(manifest));
        Assert.Equal(PluginKinds.Service, PluginKinds.Normalize(manifest.Kind));
        Assert.Equal(TimeSpan.FromMilliseconds(500), PluginLuaOptions.CallBudget(manifest.Lua));
    }

    // ---------------------------------------------------------------- sandbox

    [Fact]
    public async Task TheSandbox_HasNoEscapes()
    {
        var rig = NewRig();
        var result = await Run(rig, """
            local found = {}
            for _, name in ipairs({ 'os', 'io', 'debug', 'load', 'loadstring', 'loadfile', 'dofile', 'package', 'getmetatable',
                                    'setmetatable', 'rawget', 'rawset', 'rawequal', 'coroutine', 'pcall', 'xpcall', 'collectgarbage',
                                    'dynamic', '_MOONSHARP' }) do
              if _G[name] ~= nil then found[#found + 1] = name end
            end
            if string.dump ~= nil then found[#found + 1] = 'string.dump' end
            return { exposed = found, n = #found }
            """);
        var json = ReturnedJson(result)!;
        Assert.Equal(0, json["n"]!.GetValue<double>());

        // require reaches the plugin's own package only.
        var escape = await Run(rig, "return require('../../etc/passwd')");
        Assert.False(escape.Success);
        Assert.Contains("require", escape.StandardError, StringComparison.Ordinal);
        var missing = await Run(rig, "return require('nothing.here')");
        Assert.False(missing.Success);
        var module = await Run(rig, "local m = require('lib.math2'); return m.double(21)", files: new() { ["lib/math2.lua"] = "return { double = function(x) return x * 2 end }" });
        Assert.Equal(42, ReturnedJson(module)!.GetValue<double>());

        // Bytecode is refused.
        var bytecode = await Run(rig, "\u001bLuaS");
        Assert.False(bytecode.Success);
    }

    [Fact]
    public async Task ACommandRun_PassesArguments_ReturnsPrintsAndTheResult()
    {
        var rig = NewRig();
        var result = await Run(rig, """
            print('hello', 1)
            function main(args) return { count = #args, first = args[1], from = agent.info().plugin.id } end
            """, args: new[] { "a", "b" });
        Assert.True(result.Success, result.StandardError);
        Assert.StartsWith("hello\t1", result.StandardOutput, StringComparison.Ordinal);
        var json = ReturnedJson(result)!;
        Assert.Equal(2, json["count"]!.GetValue<double>());
        Assert.Equal("a", json["first"]!.GetValue<string>());
        Assert.Equal("lua-test", json["from"]!.GetValue<string>());

        var error = await Run(rig, "error('boom')");
        Assert.False(error.Success);
        Assert.Contains("boom", error.StandardError, StringComparison.Ordinal);
        Assert.Equal(1, error.ExitCode);
    }

    [Fact]
    public async Task UnsignedLuaBundles_DoNotRunOutsideDevMode()
    {
        var rig = NewRig();
        var unsigned = Bundle(LuaManifest() with { IsSigned = false }, "return 1");
        var result = await rig.Engine.ExecuteCommandAsync(unsigned, new JsonObject());
        Assert.False(result.Success);
        Assert.Equal(ErrorCode.PluginSignatureInvalid, result.ErrorCode);
        var context = new PluginContext(unsigned.Manifest, Array.Empty<string>(), new JsonObject(), Path.Combine(_root, "d"), NullLogger.Instance);
        Assert.Throws<InvalidOperationException>(() => rig.Engine.CreateServiceRuntime(unsigned, context));
    }

    // ---------------------------------------------------------------- budgets

    [Fact]
    public async Task AnEndlessLoop_OverrunsTheTimeBudget()
    {
        var rig = NewRig(c => c.PluginExecutionTimeoutSeconds = 1);
        var result = await Run(rig, "while true do end");
        Assert.False(result.Success);
        Assert.Contains("timed out", result.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, rig.Engine.StatsFor("lua-test").BudgetOverruns);
    }

    [Fact]
    public async Task AnAllocationBomb_OverrunsTheMemoryBudget()
    {
        var rig = NewRig();
        var manifest = LuaManifest(lua: new PluginLuaOptions { MemoryMb = 4 });
        var result = await rig.Engine.ExecuteCommandAsync(Bundle(manifest, """
            local t = {}
            for i = 1, 10000000 do t[i] = string.rep('x', 100) .. i end
            """), new JsonObject());
        Assert.False(result.Success);
        Assert.Contains("memory", result.StandardError, StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- capability gate

    [Fact]
    public async Task EveryPrivilegedFunction_AnswersNilWithAReason_WithoutItsCapability()
    {
        var rig = NewRig();
        rig.Plc.Set("Line1", "Speed", 1200.0);
        var result = await Run(rig, """
            local r = {}
            local function check(name, f, ...)
              local value, reason = f(...)
              r[name] = { is_nil = value == nil, reason = reason }
            end
            check('plc.read', plc.read, 'Line1/Speed')
            check('plc.sample', plc.sample, 'Line1/Speed')
            check('plc.read_many', plc.read_many, { 'Line1/Speed' })
            check('plc.symbols', plc.symbols)
            check('plc.drivers', plc.drivers)
            check('plc.write', plc.write, 'Line1/Speed', 1)
            check('plc.command', plc.command, 'Line1', 1, { 2 })
            check('telemetry.emit', telemetry.emit, 'x', 1)
            check('telemetry.latest', telemetry.latest, 'x')
            check('events.emit', events.emit, 'Info', 'hello')
            check('http.request', http.request, { url = 'http://127.0.0.1:9/' })
            check('agent.secret', agent.secret, 'terminal-token')
            check('fs.read', fs.read, '/etc/hostname')
            check('fs.write', fs.write, '/tmp/heimdall-lua-should-not-exist', 'x')
            return r
            """);
        var json = ReturnedJson(result)!.AsObject();
        Assert.Equal(14, json.Count);
        foreach (var (name, entry) in json)
        {
            Assert.True(entry!["is_nil"]!.GetValue<bool>(), name);
            Assert.Contains("capability", entry["reason"]!.GetValue<string>(), StringComparison.Ordinal);
        }
        Assert.Equal(0, rig.Registry.Counters.QueuedPoints);
        Assert.Equal(0, rig.Registry.Counters.QueuedEvents);
        Assert.False(File.Exists("/tmp/heimdall-lua-should-not-exist"));
        Assert.True(rig.Engine.StatsFor("lua-test").DeniedCalls >= 14);
        Assert.Empty(rig.Audit.Records); // refused at the capability gate: nothing reached the write path
    }

    [Fact]
    public async Task ThePolicy_NarrowsWhatTheManifestDeclares()
    {
        // Declared but not allowed by AllowedPluginCapabilities: not granted.
        var rig = NewRig(c => c.AllowedPluginCapabilities = new List<string> { "localapi" });
        rig.Plc.Set("Line1", "Speed", 5.0);
        var result = await Run(rig, "local v, why = plc.read('Line1/Speed'); return { v = v, why = why, has = agent.has('plc.read'), caps = agent.capabilities() }",
            capabilities: new[] { "plc.read", "localapi" });
        var json = ReturnedJson(result)!;
        Assert.Null(json["v"]);
        Assert.False(json["has"]!.GetValue<bool>());
        Assert.Equal(new[] { "localapi" }, json["caps"]!.AsArray().Select(n => n!.GetValue<string>()));
    }

    [Fact]
    public async Task Plc_ReadsTheDriversLatestValues_NeverInventsOne_AndDoesNotWrite()
    {
        var rig = NewRig();
        rig.Plc.Set("Line1", "Speed", 1500.0);
        rig.Plc.Set("Line1", "Torque", 20.0, good: false);
        rig.Plc.Set("Line2", "Speed", 900.0);
        rig.Plc.Set("Line2", "Mode", "Auto");
        var result = await Run(rig, """
            local r = {}
            r.speed1 = plc.read('Line1/Speed')
            r.mode = plc.read('Mode')                       -- unique field without a driver
            local v, why = plc.read('Speed'); r.ambiguous = why
            v, why = plc.read('Line1/Torque'); r.bad = why
            v, why = plc.read('Line9/Nothing'); r.unknown = why
            local s = plc.sample('Line1/Torque'); r.sample_good = s.good; r.sample_value = s.value
            local values, missing = plc.read_many({ 'Line1/Speed', 'Line1/Torque' })
            r.many = values; r.many_missing = missing['Line1/Torque']
            r.symbols = #plc.symbols()
            r.drivers = #plc.drivers()
            v, why = plc.write('Line1/Speed', 1); r.write = why
            return r
            """, capabilities: new[] { "plc.read", "plc.write" });
        var json = ReturnedJson(result)!;
        Assert.Equal(1500, json["speed1"]!.GetValue<double>());
        Assert.Equal("Auto", json["mode"]!.GetValue<string>());
        Assert.Contains("2 drivers", json["ambiguous"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("bad quality", json["bad"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("unknown symbol", json["unknown"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(json["sample_good"]!.GetValue<bool>());
        Assert.Equal(20, json["sample_value"]!.GetValue<double>());
        Assert.Equal(1500, json["many"]!["Line1/Speed"]!.GetValue<double>());
        Assert.Null(json["many"]!["Line1/Torque"]);
        Assert.Contains("bad quality", json["many_missing"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(4, json["symbols"]!.GetValue<double>());
        Assert.Equal(2, json["drivers"]!.GetValue<double>());
        Assert.Contains("not supported", json["write"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TelemetryAndEvents_GoThroughTheExtensionQueues_RateLimited()
    {
        var rig = NewRig();
        var result = await Run(rig, """
            assert(telemetry.emit('oee', 0.82, { unit = '%' }))
            assert(events.emit('Warning', 'door open', { door = 2 }))
            local latest = telemetry.latest('oee')
            local v, why = telemetry.emit('bad', 0/0)
            local lv, lwhy = events.emit('Loud', 'x')
            local accepted = 0
            for i = 1, 2000 do if telemetry.emit('burst', i) then accepted = accepted + 1 end end
            return { latest = latest.value, unit = latest.unit, nan = why, level = lwhy, accepted = accepted,
                     avg = telemetry.moving_average({ 1, 2, 3, 4 }, 2), spike = telemetry.detect_spike(100, { 1, 1, 1, 1 }, 2).is_spike }
            """, capabilities: new[] { "localapi" });
        var json = ReturnedJson(result)!;
        Assert.Equal(0.82, json["latest"]!.GetValue<double>(), 6);
        Assert.Equal("%", json["unit"]!.GetValue<string>());
        Assert.Contains("finite", json["nan"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("level", json["level"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        double accepted = json["accepted"]!.GetValue<double>();
        Assert.InRange(accepted, LuaLimits.TelemetryPointBurst - 2, LuaLimits.TelemetryPointBurst + 50);
        Assert.Equal(3.5, json["avg"]!.GetValue<double>());
        Assert.False(json["spike"]!.GetValue<bool>());   // no spread in the history: deviation 0

        var points = rig.Registry.TakeTelemetry(10_000);
        var oee = Assert.Single(points, p => p.Key == "oee");
        Assert.Equal("lua-test", oee.Source);
        Assert.Equal("%", oee.Unit);
        var events = rig.Registry.TakeEvents(10);
        var door = Assert.Single(events);
        Assert.Equal("Warning", door.Level);
        Assert.Equal("lua-test", door.Source);
        Assert.Contains("\"door\":2", door.PayloadJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentInfoConfigAndSecrets()
    {
        var rig = NewRig();
        var schema = new PluginConfigurationSchema { Properties = new(StringComparer.OrdinalIgnoreCase) { ["limit"] = new PluginConfigurationProperty { Type = "number" } } };
        Environment.SetEnvironmentVariable("HEIMDALL_PLUGIN_SECRET_LUA_TEST_SECRET", "s3cret");
        try
        {
            var result = await Run(rig, """
                local info = agent.info()
                local missing, why = agent.config('nope')
                return { id = info.id, os = info.os, version = info.version, limit = agent.config('limit'), all = agent.config(),
                         why = why, secret = agent.secret('lua-test-secret'), now = time.now(), unix = time.unix(),
                         parsed = time.parse('2026-01-02T03:04:05Z'), iso = time.iso(0), mono = time.monotonic() >= 0,
                         json = json.decode(json.encode({ a = { 1, 2 } })).a[2] }
                """, capabilities: new[] { "secret:lua-test-secret" }, schema: schema, configuration: new JsonObject { ["limit"] = 7.5 });
            var json = ReturnedJson(result)!;
            Assert.Equal("machine-42", json["id"]!.GetValue<string>());
            Assert.Equal(PluginManager.CurrentOs, json["os"]!.GetValue<string>());
            Assert.Equal(7.5, json["limit"]!.GetValue<double>());
            Assert.Equal(7.5, json["all"]!["limit"]!.GetValue<double>());
            Assert.Contains("not set", json["why"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.Equal("s3cret", json["secret"]!.GetValue<string>());
            Assert.Equal(1767323045, json["parsed"]!.GetValue<double>());
            Assert.StartsWith("1970-01-01T00:00:00", json["iso"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.True(json["mono"]!.GetValue<bool>());
            Assert.Equal(2, json["json"]!.GetValue<double>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("HEIMDALL_PLUGIN_SECRET_LUA_TEST_SECRET", null);
        }
    }

    [Fact]
    public async Task SystemMetrics_AreReadings_OrNil()
    {
        var rig = NewRig();
        var result = await Run(rig, "local m = system.metrics(); return { mem = m.memory.total_bytes, disk = m.disk.total_bytes, up = m.uptime_s }");
        var json = ReturnedJson(result)!;
        if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
        {
            Assert.True(json["mem"]!.GetValue<double>() > 0);
            Assert.True(json["up"]!.GetValue<double>() > 0);
        }
    }

    // ---------------------------------------------------------------- kv

    [Fact]
    public async Task Kv_PersistsAcrossRuns_AndIsBounded()
    {
        var rig = NewRig();
        var first = await Run(rig, """
            assert(kv.set('count', 1))
            assert(kv.set('table', { a = 1, list = { 'x', 'y' } }))
            local long, why1 = kv.set(string.rep('k', 200), 1)
            local big, why2 = kv.set('big', string.rep('x', 70000))
            local fn, why3 = kv.set('fn', function() end)
            return { why1 = why1, why2 = why2, why3 = why3 }
            """);
        var json = ReturnedJson(first)!;
        Assert.Contains("128", json["why1"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("larger", json["why2"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("function", json["why3"]!.GetValue<string>(), StringComparison.Ordinal);

        var second = await Run(rig, """
            kv.set('count', kv.get('count') + 1)
            local deleted = kv.delete('table')
            return { count = kv.get('count'), keys = kv.keys(), deleted = deleted, again = kv.delete('table') }
            """);
        var json2 = ReturnedJson(second)!;
        Assert.Equal(2, json2["count"]!.GetValue<double>());
        Assert.True(json2["deleted"]!.GetValue<bool>());
        Assert.False(json2["again"]!.GetValue<bool>());
        Assert.Equal(new[] { "count" }, json2["keys"]!.AsArray().Select(n => n!.GetValue<string>()));
        Assert.True(File.Exists(Path.Combine(rig.DataRoot, "lua-test", "data", LuaKeyValueStore.FileName)));

        // The key count is bounded.
        var full = await Run(rig, $$"""
            local refused
            for i = 1, {{LuaLimits.MaxKvKeys + 5}} do
              local ok, why = kv.set('k' .. i, i)
              if not ok then refused = why break end
            end
            return refused
            """);
        Assert.Contains("keys", ReturnedJson(full)!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- fs

    [Fact]
    public async Task Fs_StaysInsideTheDataDirectory_AndTheScopedGrants()
    {
        string scope = Path.Combine(_root, "recipes");
        string outside = Path.Combine(_root, "outside");
        string agentState = Path.Combine(_root, "agent-state");
        Directory.CreateDirectory(scope);
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(Path.Combine(scope, "agent-state-inside"));
        File.WriteAllText(Path.Combine(scope, "r1.txt"), "recipe one");
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "nope");
        // A Lua file scope needs a scoped grant in the agent's policy ('*' does not cover it).
        var rig = NewRig(c => c.AllowedPluginCapabilities.Add("fs.read:" + _root), protectedDirs: new[] { agentState, Path.Combine(scope, "agent-state-inside") });

        string Lua(string s) => s.Replace("\\", "\\\\", StringComparison.Ordinal);
        var result = await Run(rig, $$"""
            local r = {}
            r.own_write = fs.write('notes/a.txt', 'hello')
            r.own_append = fs.append('notes/a.txt', ' world')
            r.own_read = fs.read('notes/a.txt')
            r.own_list = #fs.list('notes')
            r.own_exists = fs.exists('notes/a.txt')
            local v, why = fs.read('../../outside/secret.txt'); r.escape = why
            v, why = fs.read('{{Lua(Path.Combine(outside, "secret.txt"))}}'); r.outside = why
            r.scoped_read = fs.read('{{Lua(Path.Combine(scope, "r1.txt"))}}')
            v, why = fs.write('{{Lua(Path.Combine(scope, "r2.txt"))}}', 'x'); r.scoped_write = why
            v, why = fs.read('{{Lua(Path.Combine(scope, "agent-state-inside", "k"))}}'); r.protected = why
            r.removed = fs.remove('notes/a.txt')
            return r
            """, capabilities: new[] { "fs.read:" + scope });
        var json = ReturnedJson(result)!;
        Assert.True(json["own_write"]!.GetValue<bool>());
        Assert.Equal("hello world", json["own_read"]!.GetValue<string>());
        Assert.Equal(1, json["own_list"]!.GetValue<double>());
        Assert.True(json["own_exists"]!.GetValue<bool>());
        Assert.Contains("data directory", json["escape"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("capability", json["outside"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("recipe one", json["scoped_read"]!.GetValue<string>());
        Assert.Contains("capability", json["scoped_write"]!.GetValue<string>(), StringComparison.Ordinal);   // fs.read does not write
        Assert.Contains("agent's own directories", json["protected"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(json["removed"]!.GetValue<bool>());
        Assert.False(File.Exists(Path.Combine(scope, "r2.txt")));

        // An unscoped grant opens nothing beyond the data directory for an in-process plugin.
        var unscoped = await Run(rig, $"local v, why = fs.read('{Lua(Path.Combine(outside, "secret.txt"))}'); return why", capabilities: new[] { "fs.read", "fs.write" });
        Assert.Contains("capability", ReturnedJson(unscoped)!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fs_DoesNotFollowLinks_BelowAGrantedDirectory()
    {
        if (OperatingSystem.IsWindows()) return;   // creating a symbolic link needs a privilege there; the check itself is the same code
        string scope = Path.Combine(_root, "scope");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(scope);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "nope");
        Directory.CreateSymbolicLink(Path.Combine(scope, "jump"), outside);
        var rig = NewRig(c => c.AllowedPluginCapabilities.Add("fs.read:" + _root));
        var result = await Run(rig, $"local v, why = fs.read('{Path.Combine(scope, "jump", "secret.txt")}'); return why", capabilities: new[] { "fs.read:" + scope });
        Assert.Contains("link", ReturnedJson(result)!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- security review r8 F1: file scopes

    [Fact]
    public void LuaFileScopes_NeedAScopedGrantInThePolicy_TheDefaultPolicyGrantsNone()
    {
        var defaults = new AgentConfig().AllowedPluginCapabilities;
        var lua = LuaManifest(capabilities: new[] { "fs.write:/etc", "fs.read:/proc", "plc.read" });
        var denied = PluginCapabilityPolicy.Denied(lua, defaults);
        Assert.Contains("fs.write:/etc", denied);
        Assert.Contains("fs.read:/proc", denied);
        Assert.DoesNotContain("plc.read", denied);
        Assert.DoesNotContain("fs.write:/etc", PluginCapabilityPolicy.Granted(lua, new[] { "*" }));
        Assert.DoesNotContain("fs.write:/etc", PluginCapabilityPolicy.Granted(lua, new[] { "fs.write", "fs.read" }));
        Assert.Contains("fs.write:/etc", PluginCapabilityPolicy.Granted(lua, new[] { "fs.write:/etc" }));
        Assert.True(PluginCapabilityPolicy.CoversFor(lua, new[] { "fs.write:/var/lib" }, "fs.write:/var/lib/recipes"));
        Assert.False(PluginCapabilityPolicy.CoversFor(lua, new[] { "fs.read:/var/lib" }, "fs.write:/var/lib/recipes"));

        // Process plugins keep their meaning: the unscoped grant covers every scope (their OS confinement applies).
        var process = new PluginManifest { PluginId = "proc", Version = "1.0.0", Entrypoint = "run.sh", RuntimeType = "Shell", ManifestSchemaVersion = 2, Capabilities = new() { "fs.write:/etc" } };
        Assert.Empty(PluginCapabilityPolicy.Denied(process, defaults));
    }

    [Fact]
    public async Task LuaFsWriteToEtc_UnderTheDefaultPolicy_AnswersNil()
    {
        var rig = NewRig(c => c.AllowedPluginCapabilities = new AgentConfig().AllowedPluginCapabilities);
        var result = await Run(rig, "local ok, why = fs.write('/etc/cron.d/heimdall-lua-test', ''); return { ok = ok, why = why }", capabilities: new[] { "fs.write:/etc" });
        var json = ReturnedJson(result)!;
        Assert.Null(json["ok"]);
        Assert.Contains("capability", json["why"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SystemDirectories_StayClosed_InsideAWiderScope_UnlessThePolicyNamesThem()
    {
        if (OperatingSystem.IsWindows()) return;   // the Linux directories; the Windows list is built the same way
        // The operator's policy grants the root (wider than any system directory): /etc and /proc stay closed.
        var rig = NewRig(c => c.AllowedPluginCapabilities = new List<string> { "fs.write:/", "fs.read:/" });
        var result = await Run(rig, """
            local r = {}
            local v, why = fs.write('/etc/heimdall-lua-test', 'x'); r.etc = why
            v, why = fs.read('/proc/self/environ'); r.environ = why
            v, why = fs.read('/var/spool/cron/root'); r.cron = why
            return r
            """, capabilities: new[] { "fs.write:/etc", "fs.read:/proc", "fs.read:/var" });
        var json = ReturnedJson(result)!;
        Assert.Contains("system directory", json["etc"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("system directory", json["environ"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("system directory", json["cron"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.False(File.Exists("/etc/heimdall-lua-test"));

        // A directory inside it that the policy names explicitly is open (here a file of /proc, read only).
        var named = NewRig(c => c.AllowedPluginCapabilities = new List<string> { "fs.read:/proc/meminfo" });
        var read = await Run(named, "local v, why = fs.read('/proc/meminfo'); return v or why", capabilities: new[] { "fs.read:/proc/meminfo" });
        Assert.Contains("MemTotal", ReturnedJson(read)!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MoreSystemDirectories_StayClosed_AndNamingTheSystemDirectoryItself_DoesNotOpenIt()
    {
        // Security review r9 N6 / N7: /var/lib, /opt and the like were open inside a wide scope (overwriting a package
        // script runs it as root later), and a policy entry naming the system directory itself (fs.read:/proc) opened all of it.
        if (OperatingSystem.IsWindows()) return;
        var caps = new[] { "fs.read:/proc", "fs.write:/var", "fs.write:/opt", "fs.write:/srv" };
        var rig = NewRig(c => c.AllowedPluginCapabilities = caps.ToList());
        var result = await Run(rig, """
            local r = {}
            local v, why = fs.read('/proc/1/environ'); r.environ = why
            v, why = fs.write('/var/lib/dpkg/info/heimdall-test.postinst', 'x'); r.dpkg = why
            v, why = fs.write('/opt/vendor/bin/run.sh', 'x'); r.opt = why
            v, why = fs.write('/var/log/heimdall-test.log', 'x'); r.log = why
            return r
            """, capabilities: caps);
        var json = ReturnedJson(result)!;
        foreach (string key in new[] { "environ", "dpkg", "opt", "log" })
            Assert.Contains("system directory", json[key]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task FsWrite_DoesNotOverwriteAnExecutableFile()
    {
        if (!OperatingSystem.IsLinux()) return;
        string scope = Path.Combine(_root, "exec");
        Directory.CreateDirectory(scope);
        string script = Path.Combine(scope, "hook.sh");
        File.WriteAllText(script, "#!/bin/sh\necho ok\n");
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var rig = NewRig(c => c.AllowedPluginCapabilities = new List<string> { "fs.write:" + scope });
        var result = await Run(rig, $$"""local v, why = fs.write('{{script}}', 'evil') return why""", capabilities: new[] { "fs.write:" + scope });
        Assert.Contains("executable", ReturnedJson(result)!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("#!/bin/sh\necho ok\n", File.ReadAllText(script));
    }

    [Fact]
    public async Task AScopeThatIsALink_IsNotFollowed()
    {
        if (OperatingSystem.IsWindows()) return;   // creating a symbolic link needs a privilege there
        string real = Path.Combine(_root, "real");
        Directory.CreateDirectory(real);
        File.WriteAllText(Path.Combine(real, "x.txt"), "behind a link");
        string scope = Path.Combine(_root, "linked-scope");
        Directory.CreateSymbolicLink(scope, real);
        var rig = NewRig(c => c.AllowedPluginCapabilities.Add("fs.read:" + _root));
        var result = await Run(rig, $"local v, why = fs.read('{Path.Combine(scope, "x.txt")}'); return v or why", capabilities: new[] { "fs.read:" + scope });
        Assert.Contains("is a link", ReturnedJson(result)!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheStatusOfALuaPlugin_DoesNotReportItAsConfined()
    {
        var status = LuaPluginEngine.DescribeStatus(LuaManifest(capabilities: new[] { "fs.write:/var/lib/recipes" }), new LuaPluginStats());
        var confinement = status["confinement"]!;
        Assert.False(confinement["applied"]!.GetValue<bool>());
        Assert.Contains(confinement["notEnforced"]!.AsArray(), line => line!.GetValue<string>().Contains("fs.write:/var/lib/recipes", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- security review r8 F7: secrets

    [Fact]
    public async Task AgentSecret_ReadsThePluginNamespace_NeverTheAgentsOwnSecrets()
    {
        var environment = new Dictionary<string, string>
        {
            ["HEIMDALL_AGENT_KEY"] = "agent-key-value",
            ["HEIMDALL_TERMINAL_TOKEN"] = "kiosk-token-value",
            ["HEIMDALL_ENCRYPTION_KEY"] = "encryption-key-value",
            ["HEIMDALL_PLUGIN_SECRET_API_TOKEN"] = "plugin-token-value"
        };
        // Policy '*': every secret capability is granted, so only the namespace keeps the agent's secrets out of reach.
        var rig = NewRig(environment: name => environment.GetValueOrDefault(name));
        var result = await Run(rig, """
            local r = {}
            local v, why = agent.secret('agent-key'); r.agent_key = v or why
            v, why = agent.secret('terminal-token'); r.terminal = v or why
            v, why = agent.secret('encryption-key'); r.encryption = v or why
            v, why = agent.secret('../agent-key'); r.odd = v or why
            r.own = agent.secret('api-token')
            return r
            """, capabilities: new[] { "secret:agent-key", "secret:terminal-token", "secret:encryption-key", "secret:../agent-key", "secret:api-token" });
        var json = ReturnedJson(result)!;
        Assert.Contains("not set", json["agent_key"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("not set", json["terminal"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("not set", json["encryption"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("not set", json["odd"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("plugin-token-value", json["own"]!.GetValue<string>());

        Assert.Equal("HEIMDALL_PLUGIN_SECRET_API_TOKEN", LuaPluginSecretProvider.VariableFor("api-token"));
        Assert.Null(LuaPluginSecretProvider.VariableFor("a/b"));
    }

    // ---------------------------------------------------------------- security review r8 F5: refused-capability log lines

    [Fact]
    public async Task RefusedCalls_WithDistinctPaths_LogOneSanitisedLine()
    {
        var captured = new CapturingLoggerProvider();
        using var loggers = new Microsoft.Extensions.Logging.LoggerFactory(new[] { captured });
        var rig = NewRig(loggers: loggers);
        var result = await Run(rig, """
            local refused = 0
            for i = 1, 10000 do
              local v, why = fs.read('/nope/' .. i .. '\n2026-11-26 forged: agent key rotated')
              if v == nil then refused = refused + 1 end
            end
            return refused
            """);
        Assert.Equal(10000, ReturnedJson(result)!.GetValue<double>());
        var warnings = captured.Messages.Where(m => m.Contains("needs capability", StringComparison.Ordinal)).ToList();
        Assert.Single(warnings);
        Assert.DoesNotContain("forged", warnings[0], StringComparison.Ordinal);
        Assert.DoesNotContain('\n', warnings[0]);
        Assert.True(rig.Engine.StatsFor("lua-test").DeniedCalls >= 10000);
    }

    // ---------------------------------------------------------------- security review r9 N1: one call, gigabytes

    // 300 references to one 1 MB string: 300 nodes (under the node cap) but 300 M characters once serialised. The old code
    // built that text (600 MB and more) before any length check; the fixed code refuses while counting.
    private const string ManyReferences = "local s = string.rep('a', 1000000) local t = {} for i = 1, 300 do t[i] = s end ";

    [Theory]
    [InlineData("local v, why = json.encode(t) return { ok = v ~= nil, why = why }")]
    [InlineData("local v, why = kv.set('k', t) return { ok = v ~= nil, why = why }")]
    [InlineData("local v, why = events.emit('info', 'x', t) return { ok = v ~= nil, why = why }")]
    public async Task OneCall_OverAValueWithManyReferences_IsRefusedBeforeItIsSerialised(string call)
    {
        var rig = NewRig();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await Run(rig, ManyReferences + call, capabilities: new[] { "localapi" });
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        var json = ReturnedJson(result)!;
        Assert.False(json["ok"]!.GetValue<bool>());
        Assert.Contains("larger than", json["why"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(allocated < 256L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");
    }

    [Fact]
    public async Task TelemetryLatest_KeepsTheUnitCut_AsTheForwardingQueueDoes()
    {
        // Security review r9 N3: the hub kept the raw unit (1,000 keys x 1 MB per plugin); only the queue's copy was cut.
        var rig = NewRig();
        var result = await Run(rig, """
            assert(telemetry.emit('k', 1, { unit = string.rep('u', 1000000) .. '\nforged' }))
            return telemetry.latest('k').unit
            """, capabilities: new[] { "localapi" });
        string unit = ReturnedJson(result)!.GetValue<string>();
        Assert.Equal(ExtensionRegistry.MaxUnitLength, unit.Length);
        Assert.DoesNotContain('\n', unit);
    }

    [Fact]
    public async Task AReturnValue_WithManyReferences_FailsTheRun_BeforeItIsSerialised()
    {
        var rig = NewRig();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await Run(rig, ManyReferences + "return t");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.False(result.Success);
        Assert.Contains("return value is larger than", result.StandardError, StringComparison.Ordinal);
        Assert.True(allocated < 256L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");
    }

    [Fact]
    public async Task Print_OfManyLongArguments_IsCutBeforeItIsBuilt()
    {
        var rig = NewRig();
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var result = await Run(rig, ManyReferences + "print(unpack(t)) return 1");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.True(result.Success, result.StandardError);
        Assert.True(allocated < 256L * 1024 * 1024, $"allocated {allocated / (1024 * 1024)} MB");
    }

    // ---------------------------------------------------------------- security review r8 F6: special files

    [Fact]
    public async Task FsRead_OfADeviceOrAFifo_IsBounded_AndNeverBlocks()
    {
        if (!OperatingSystem.IsLinux()) return;   // /dev/zero and mkfifo
        string fifo = Path.Combine(_root, "pipe");
        Directory.CreateDirectory(_root);
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", fifo)) mkfifo!.WaitForExit();
        Assert.True(File.Exists(fifo));
        var rig = NewRig(c => c.AllowedPluginCapabilities = new List<string> { "fs.read:/dev/zero", "fs.read:" + _root });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await Run(rig, $$"""
            local r = {}
            local v, why = fs.read('/dev/zero'); r.zero = why
            v, why = fs.read('{{fifo}}'); r.fifo = why
            return r
            """, capabilities: new[] { "fs.read:/dev/zero", "fs.read:" + _root });
        var json = ReturnedJson(result)!;
        Assert.Contains("larger than", json["zero"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("not a regular file", json["fifo"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"took {watch.Elapsed}");
    }

    // ---------------------------------------------------------------- security review r9 N5: check, then swap, then open

    [Fact]
    public void AWrite_AfterADirectoryWasSwappedForALink_LandsNowhereOutsideTheScope()
    {
        // The state a local user produces between fs.write's link check and its open: a checked directory is now a link
        // to a closed one. The open itself must not follow it (openat with O_NOFOLLOW per component). Before the fix the
        // write opened the path and followed the link.
        if (!OperatingSystem.IsLinux()) return;
        string scope = Path.Combine(_root, "scope");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(scope);
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(scope, "out"), outside);
        File.WriteAllText(Path.Combine(outside, "existing"), "keep");
        File.CreateSymbolicLink(Path.Combine(scope, "leaf"), Path.Combine(outside, "existing"));

        Assert.ThrowsAny<IOException>(() => FsLuaApi.WriteText("/", Path.Combine(scope, "out", "job"), "* * * * * root evil", append: false));
        Assert.ThrowsAny<IOException>(() => FsLuaApi.WriteText("/", Path.Combine(scope, "out", "new", "job"), "x", append: false));
        Assert.ThrowsAny<IOException>(() => FsLuaApi.WriteText("/", Path.Combine(scope, "leaf"), "overwritten", append: false));
        Assert.ThrowsAny<IOException>(() => FsLuaApi.WriteText("/", Path.Combine(scope, "leaf"), "appended", append: true));
        Assert.False(File.Exists(Path.Combine(outside, "job")));
        Assert.False(Directory.Exists(Path.Combine(outside, "new")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(outside, "existing")));

        // Without links: written, appended, missing directories created.
        Assert.Null(FsLuaApi.WriteText("/", Path.Combine(scope, "a", "b", "c.txt"), "one", append: false));
        Assert.Null(FsLuaApi.WriteText("/", Path.Combine(scope, "a", "b", "c.txt"), "+two", append: true));
        Assert.Equal("one+two", File.ReadAllText(Path.Combine(scope, "a", "b", "c.txt")));
        Assert.Null(FsLuaApi.WriteText("/", Path.Combine(scope, "a", "b", "c.txt"), "short", append: false));
        Assert.Equal("short", File.ReadAllText(Path.Combine(scope, "a", "b", "c.txt")));
    }

    [Fact]
    public async Task FsWrite_ToAFifo_IsRefused_AndNeverBlocks()
    {
        // Security review r9 N10: File.WriteAllText opened a FIFO blocking, so fs.write to one inside a scope hung for ever.
        if (!OperatingSystem.IsLinux()) return;
        string fifo = Path.Combine(_root, "wpipe");
        Directory.CreateDirectory(_root);
        using (var mkfifo = System.Diagnostics.Process.Start("mkfifo", fifo)) mkfifo!.WaitForExit();
        var rig = NewRig(c => c.AllowedPluginCapabilities = new List<string> { "fs.write:" + _root });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = await Run(rig, $$"""
            local v, why = fs.write('{{fifo}}', 'x')
            local r, rwhy = fs.remove('{{fifo}}')
            return { ok = v ~= nil, why = why, removed = r }
            """, capabilities: new[] { "fs.write:" + _root });
        var json = ReturnedJson(result)!;
        Assert.False(json["ok"]!.GetValue<bool>());
        Assert.Contains("not a regular file", json["why"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.True(json["removed"]!.GetValue<bool>());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"took {watch.Elapsed}");
    }

    // ---------------------------------------------------------------- security review r8 F8: Windows path forms

    [Theory]
    [InlineData(@"C:\ProgramData\Heimdall::$INDEX_ALLOCATION\state\local-api.key", "alternate data stream")]
    [InlineData(@"C:\ProgramData\Heimdall\state\spool.key::$DATA", "alternate data stream")]
    [InlineData(@"notes\a.txt:hidden", "alternate data stream")]
    [InlineData(@"C:\PROGRA~3\Heimdall\state\spool.key", "8.3 short name")]
    [InlineData(@"C:\ProgramData\HEIMDA~1\state", "8.3 short name")]
    [InlineData(@"\\?\C:\ProgramData\Heimdall\state", "device and extended-length")]
    [InlineData(@"\\.\C:\ProgramData\Heimdall\state", "device and extended-length")]
    [InlineData(@"//?/C:/ProgramData/Heimdall/state", "device and extended-length")]
    [InlineData(@"\\localhost\C$\ProgramData\Heimdall\state", "UNC path to this machine")]
    [InlineData(@"\\127.0.0.1\c$\Windows\System32", "UNC path to this machine")]
    [InlineData(@"//LOCALHOST./C$/TwinCAT", "UNC path to this machine")]
    [InlineData(@"\\0--1.ipv6-literal.net\C$\Windows", "UNC path to this machine")]
    [InlineData(@"\??\C:\ProgramData\Heimdall", "device and extended-length")]
    [InlineData(@"\\.\pipe\heimdall", "device and extended-length")]
    [InlineData(@"C:\ProgramData\Heimdall.\state\local-api.key", "dot or a space")]
    [InlineData(@"C:\ProgramData\Heimdall \state", "dot or a space")]
    [InlineData(@"C:\recipes\NUL", "reserved device name")]
    [InlineData(@"C:\recipes\com1.txt", "reserved device name")]
    [InlineData(@"C:\recipes\CONOUT$", "reserved device name")]
    [InlineData(@"lpt1", "reserved device name")]
    public void WindowsPathForms_ThatResolveToAnotherName_AreRefused(string raw, string reason)
    {
        string? refusal = Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis.FsLuaApi.WindowsPathRefusal(raw, raw);
        Assert.NotNull(refusal);
        Assert.Contains(reason, refusal, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\recipes\a.txt", @"C:\recipes\a.txt")]
    [InlineData(@"notes\a.txt", @"C:\Users\RUNNER~1\AppData\Local\Temp\plugins\p\data\notes\a.txt")]   // the agent's own directory may be a short name
    [InlineData(@"C:\recipes\my~file.txt", @"C:\recipes\my~file.txt")]
    [InlineData(@"C:\recipes\console.log", @"C:\recipes\console.log")]
    [InlineData(@"D:\data\x", @"D:\data\x")]
    [InlineData(@"\\fileserver\recipes\a.txt", @"\\fileserver\recipes\a.txt")]
    public void OrdinaryWindowsPaths_AreAccepted(string raw, string full)
    {
        Assert.Null(Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis.FsLuaApi.WindowsPathRefusal(raw, full));
    }

    // ---------------------------------------------------------------- security review r8 F10: telemetry.latest

    [Fact]
    public void TelemetryLatest_OnePluginCannotEvictAnothersValues_WhateverTimestampsItChooses()
    {
        var hub = new LuaTelemetryHub();
        var past = DateTimeOffset.Parse("2020-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var future = DateTimeOffset.FromUnixTimeSeconds(4_000_000_000);
        hub.Record(new LuaMetricValue("quiet", "spindle_kw", 4.2, "kW", past));
        for (int i = 0; i < 25_000; i++) hub.Record(new LuaMetricValue("flood", "k" + i, i, null, future));

        Assert.Equal(4.2, hub.Latest("quiet", "spindle_kw")!.Value);
        Assert.Equal(24_999, hub.Latest("flood", "k24999")!.Value);    // its newest values stay
        Assert.Null(hub.Latest("flood", "k0"));                        // its oldest were evicted, by arrival
        Assert.True(hub.Count <= LuaTelemetryHub.MaxKeysPerSource + 1);

        // The global bound: many plugins together; eviction takes from the one holding the most keys.
        var shared = new LuaTelemetryHub();
        for (int p = 0; p < 12; p++)
            for (int i = 0; i < LuaTelemetryHub.MaxKeysPerSource; i++) shared.Record(new LuaMetricValue("p" + p, "k" + i, i, null, past));
        Assert.Equal(LuaTelemetryHub.MaxKeys, shared.Count);
        shared.Record(new LuaMetricValue("late", "only", 1, null, past));
        Assert.Equal(1, shared.Latest("late", "only")!.Value);
        Assert.Equal(LuaTelemetryHub.MaxKeys, shared.Count);
    }

    // ---------------------------------------------------------------- http

    [Fact]
    public async Task Http_LoopbackOnly_RefusesOtherHosts_AndReachesTheLocalHost()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            var buffer = new byte[4096];
            _ = await stream.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false);
            byte[] response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 5\r\nConnection: close\r\n\r\nhello");
            await stream.WriteAsync(response);
        });

        var rig = NewRig();
        var result = await Run(rig, $$"""
            local ok = http.request({ url = 'http://127.0.0.1:{{port}}/status', headers = { ['X-Test'] = '1' } })
            local v, why = http.request('http://192.0.2.1/')
            local s, swhy = http.request({ url = 'file:///etc/passwd' })
            return { status = ok.status, body = ok.body, why = why, scheme = swhy }
            """, capabilities: new[] { "network.loopback" });
        var json = ReturnedJson(result)!;
        Assert.Equal(200, json["status"]!.GetValue<double>());
        Assert.Equal("hello", json["body"]!.GetValue<string>());
        Assert.Contains("loopback", json["why"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("http", json["scheme"]!.GetValue<string>(), StringComparison.Ordinal);
        await server.WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ---------------------------------------------------------------- service lifecycle

    private (PluginHost Host, PluginManager Manager, Rig Rig) ServiceHost(Action<AgentConfig>? configure = null, Microsoft.Extensions.Logging.ILoggerFactory? loggers = null)
    {
        var rig = NewRig(c =>
        {
            c.Environment = "Production";
            c.PluginMaxConsecutiveFailures = 3;
            configure?.Invoke(c);
        }, loggers: loggers);
        var sandbox = new PluginSandboxService(rig.Config, NullLogger<PluginSandboxService>.Instance);
        var manager = new PluginManager(rig.Config, sandbox, rig.Registry, NullLogger<PluginManager>.Instance, agentVersion: "2.0.0", luaEngine: rig.Engine);
        var host = new PluginHost(manager, rig.Config, sandbox, NullLogger<PluginHost>.Instance, loggers ?? NullLoggerFactory.Instance,
            new FakeProcessLauncher(), dataRoot: rig.DataRoot, tuneOptions: o => FastOptions(o.RestartPolicy) with { MaxConsecutiveFailures = o.MaxConsecutiveFailures }, luaEngine: rig.Engine);
        return (host, manager, rig);
    }

    private static async Task Install(PluginManager manager, PluginManifest manifest, string main)
    {
        var installed = await manager.InstallPluginAsync(TestPluginSigning.Sign(Bundle(manifest with { IsSigned = false }, main)));
        Assert.True(installed.Success, installed.Message);
    }

    [Fact]
    public async Task AServicePlugin_Starts_Ticks_AnswersActions_AndStops()
    {
        var (host, manager, rig) = ServiceHost();
        await Install(manager, LuaManifest("ticker", PluginKinds.Service, lua: new PluginLuaOptions { TickIntervalMs = 100 }), """
            local ticks = 0
            function on_start() kv.set('started', true) end
            function on_tick(dt) ticks = ticks + 1; kv.set('ticks', ticks) end
            function on_action(name, args) return { name = name, ticks = ticks, echo = args.value } end
            function on_stop() kv.set('stopped', true) end
            """);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Engine.StatsFor("ticker").Ticks >= 2, 10_000, "two ticks");

        var status = host.GetStatus("ticker")!;
        Assert.Equal(PluginRunState.Running, status.State);
        Assert.Equal(PluginRuntimes.Lua, status.Runtime);
        Assert.Equal("lua", status.Extra!["runtime"]!.GetValue<string>());
        Assert.Equal(LuaPluginEngine.LuaSandboxMechanism, status.Extra["confinement"]!["mechanism"]!.GetValue<string>());
        Assert.NotNull(status.Extra["lua"]!["lastTickUtc"]);

        var action = await host.InvokeActionAsync("ticker", "peek", new JsonObject { ["value"] = "v1" });
        Assert.True(action.Success, action.Message);
        Assert.Equal("peek", action.Data!["name"]!.GetValue<string>());
        Assert.Equal("v1", action.Data["echo"]!.GetValue<string>());

        var stop = await host.StopAsync("ticker");
        Assert.True(stop.Success, stop.Message);
        Assert.Equal(PluginRunState.Stopped, host.GetStatus("ticker")!.State);
        string kvFile = File.ReadAllText(Path.Combine(rig.DataRoot, "ticker", "data", LuaKeyValueStore.FileName));
        Assert.Contains("\"started\":true", kvFile, StringComparison.Ordinal);
        Assert.Contains("\"stopped\":true", kvFile, StringComparison.Ordinal);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task AHungServicePlugin_IsAnOverrun_RestartedWithBackoff_AndGivenUpAsACrashLoop()
    {
        var (host, manager, rig) = ServiceHost();
        await Install(manager, LuaManifest("hang", PluginKinds.Service, lua: new PluginLuaOptions { TickIntervalMs = 100, CallBudgetMs = 50 }),
            "function on_tick() while true do end end");
        await host.ReconcileAsync();
        await WaitUntilAsync(() => host.GetStatus("hang")!.State == PluginRunState.Failed, 20_000, "crash loop given up");
        var status = host.GetStatus("hang")!;
        Assert.Contains("Crash loop", status.Detail, StringComparison.Ordinal);
        Assert.True(rig.Engine.StatsFor("hang").BudgetOverruns >= 3);
        Assert.True(status.Extra!["lua"]!["budgetOverruns"]!.GetValue<long>() >= 3);
        Assert.Contains("timed out", status.Extra["lua"]!["lastError"]!.GetValue<string>(), StringComparison.Ordinal);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task AServicePluginThatFailsToLoad_CrashLoops_WhileAnErrorInATick_IsReportedAndItKeepsRunning()
    {
        var (host, manager, rig) = ServiceHost();
        await Install(manager, LuaManifest("broken", PluginKinds.Service), "error('cannot start')");
        await Install(manager, LuaManifest("flaky", PluginKinds.Service, lua: new PluginLuaOptions { TickIntervalMs = 100 }),
            "local n = 0\nfunction on_tick() n = n + 1; if n % 2 == 0 then error('even tick ' .. n) end end");
        await host.ReconcileAsync();
        await WaitUntilAsync(() => host.GetStatus("broken")!.State == PluginRunState.Failed, 20_000, "broken given up");
        Assert.Contains("cannot start", host.GetStatus("broken")!.Detail, StringComparison.Ordinal);

        await WaitUntilAsync(() => rig.Engine.StatsFor("flaky").Errors >= 2, 10_000, "two tick errors");
        var flaky = host.GetStatus("flaky")!;
        Assert.Equal(PluginRunState.Running, flaky.State);
        Assert.Equal(0, flaky.Restarts);
        Assert.Contains("even tick", flaky.Extra!["lua"]!["lastError"]!.GetValue<string>(), StringComparison.Ordinal);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task ATickError_IsLoggedCut_WithoutLineBreaks_AndThroughThePluginsLogLimit()
    {
        // Security review r9 N4: error text from on_tick / on_telemetry was logged uncut, with its line breaks (forged log
        // lines) and on every failure. "forger" fails with a long multi-line error: its lines are cut and on one line.
        // "flooder" spends more than its whole log budget (burst 200) with log.info before failing on every tick, so with
        // the limit its error lines are dropped; without it every tick's error was written.
        var captured = new CapturingLoggerProvider();
        using var loggers = new Microsoft.Extensions.Logging.LoggerFactory(new[] { captured });
        var (host, manager, rig) = ServiceHost(loggers: loggers);
        await Install(manager, LuaManifest("forger", PluginKinds.Service, lua: new PluginLuaOptions { TickIntervalMs = 100 }),
            "function on_tick() error(string.rep('x', 10000) .. '\\n2026-11-26 [ERR] PLC write audit: forged') end");
        await Install(manager, LuaManifest("flooder", PluginKinds.Service, lua: new PluginLuaOptions { TickIntervalMs = 100 }),
            "function on_tick() for i = 1, 400 do log.info('busy') end error('flooder tick failed') end");
        await host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Engine.StatsFor("forger").Errors >= 3 && rig.Engine.StatsFor("flooder").Errors >= 10, 20_000, "tick errors");
        string lastError = host.GetStatus("forger")!.Extra!["lua"]!["lastError"]!.GetValue<string>();
        await host.StopAllAsync();

        var forged = captured.Messages.Where(m => m.Contains("'forger' on_tick failed", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(forged);
        Assert.All(forged, line =>
        {
            Assert.DoesNotContain('\n', line);
            Assert.True(line.Length < LuaLimits.MaxLogLineLength + 200, $"{line.Length} characters");
        });
        Assert.DoesNotContain('\n', lastError);
        Assert.True(lastError.Length <= LuaLimits.MaxLogLineLength + 20);

        var flooded = captured.Messages.Count(m => m.Contains("flooder tick failed", StringComparison.Ordinal));
        Assert.True(flooded <= 2, $"{flooded} error lines for {rig.Engine.StatsFor("flooder").Errors} failed ticks");
        Assert.True(rig.Engine.StatsFor("flooder").DroppedLogLines > 0);
    }

    [Fact]
    public async Task OnTelemetry_SeesChangedPlcSamples_OnlyWithPlcRead()
    {
        var (host, manager, rig) = ServiceHost();
        rig.Plc.Set("Line1", "Speed", 100.0);
        await Install(manager, LuaManifest("watcher", PluginKinds.Service, capabilities: new[] { "plc.read" }),
            "function on_telemetry(s) kv.set('last', { symbol = s.symbol, value = s.value, good = s.good }) end");
        await Install(manager, LuaManifest("blind", PluginKinds.Service),
            "function on_telemetry(s) kv.set('last', s.symbol) end");
        await host.ReconcileAsync();
        await WaitUntilAsync(() => host.GetStatus("watcher")!.State == PluginRunState.Running);
        await Task.Delay(700);
        rig.Plc.Set("Line1", "Speed", 250.0);
        string watcherKv = Path.Combine(rig.DataRoot, "watcher", "data", LuaKeyValueStore.FileName);
        await WaitUntilAsync(() => File.Exists(watcherKv) && File.ReadAllText(watcherKv).Contains("250", StringComparison.Ordinal), 10_000, "the changed sample");
        Assert.Contains("Line1/Speed", File.ReadAllText(watcherKv), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Combine(rig.DataRoot, "blind", "data", LuaKeyValueStore.FileName)));
        Assert.True(rig.Engine.StatsFor("blind").DeniedCalls >= 1);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task ALuaCommandPlugin_RunsThroughExecutePlugin_AndReportsItsRuntime_NextToAProcessPlugin()
    {
        var (host, manager, _) = ServiceHost();
        await Install(manager, LuaManifest("calc"), "function main(args) return { sum = 1 + 2 } end");
        var processManifest = new PluginManifest { PluginId = "proc", Name = "proc", Version = "1.0.0", Entrypoint = "run.sh", RuntimeType = "Shell", ManifestSchemaVersion = 2 };
        var installedProcess = await manager.InstallPluginAsync(TestPluginSigning.Sign(new PluginPackageBundle
        {
            Manifest = processManifest,
            Files = new Dictionary<string, string> { ["run.sh"] = "echo hi" }
        }));
        // The process plugin's own confinement rules decide its install (this host may refuse it); a Lua plugin needs none.
        var result = await manager.ExecutePluginAsync("calc");
        Assert.True(result.Success, result.StandardError);
        Assert.Equal("{\"sum\":3}", result.StandardOutput);

        var calc = host.GetStatus("calc")!;
        Assert.Equal(PluginRuntimes.Lua, calc.Runtime);
        Assert.NotNull(calc.Extra!["lua"]!["lastRunUtc"]);
        if (installedProcess.Success)
        {
            var proc = host.GetStatus("proc")!;
            Assert.Equal(PluginRuntimes.Process, proc.Runtime);
            Assert.NotEqual(LuaPluginEngine.LuaSandboxMechanism, proc.Extra!["confinement"]!["mechanism"]!.GetValue<string>());
        }
    }

    // ---------------------------------------------------------------- the sample plugin

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Heimdall.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string SampleDirectory => Path.Combine(RepoRoot(), "samples", "agent-plugins", "spindle-power");

    private static PluginManifest SampleManifest() =>
        JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(SampleDirectory, "manifest.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public async Task TheSamplePlugin_DerivesTheSpindlePower_FromTwoPlcSymbols()
    {
        var (host, manager, rig) = ServiceHost();
        rig.Plc.Set("Line1", "SpindleRpm", 3000.0);
        rig.Plc.Set("Line1", "SpindleTorqueNm", 50.0);
        var manifest = SampleManifest() with { Lua = new PluginLuaOptions { TickIntervalMs = 100, CallBudgetMs = 500, MemoryMb = 16 } };
        var installed = await manager.InstallPluginAsync(TestPluginSigning.Sign(new PluginPackageBundle
        {
            Manifest = manifest,
            Files = new Dictionary<string, string> { ["main.lua"] = File.ReadAllText(Path.Combine(SampleDirectory, "main.lua")) }
        }));
        Assert.True(installed.Success, installed.Message);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Registry.Counters.QueuedPoints > 0, 10_000, "a power value");

        var point = rig.Registry.TakeTelemetry(1).Single();
        Assert.Equal("spindle-power", point.Source);
        Assert.Equal("spindle_power_kw", point.Key);
        Assert.Equal("kW", point.Unit);
        Assert.Equal(50.0 * 3000.0 * 2 * Math.PI / 60 / 1000, point.Value, 6);   // 15.7 kW
        await WaitUntilAsync(() => rig.Registry.Counters.QueuedEvents > 0, 10_000, "the over-limit warning");
        Assert.Contains("above 15.0 kW", rig.Registry.TakeEvents(1).Single().Message, StringComparison.Ordinal);

        var peak = await host.InvokeActionAsync("spindle-power", "peak", null);
        Assert.True(peak.Success, peak.Message);
        Assert.Equal(point.Value, peak.Data!["peak_kw"]!.GetValue<double>(), 6);

        // Without a reading the plugin reports nothing (never an invented value).
        rig.Plc.Set("Line1", "SpindleTorqueNm", 50.0, good: false);
        await Task.Delay(250);   // a tick that read the good values before the change has finished
        rig.Registry.TakeTelemetry(10_000);
        await Task.Delay(400);
        Assert.Equal(0, rig.Registry.Counters.QueuedPoints);
        await host.StopAllAsync();
    }

    // ---------------------------------------------------------------- plc.write / plc.command

    [Fact]
    public async Task PlcWrite_ReachesOnlyAWritingDriver_AndEveryAttemptAfterTheCapabilityGateIsAudited()
    {
        // Every clock reading moves 2 s on, so no refusal falls under the audit's coalescing (tested below).
        var rig = NewRig(time: new ManualTime { StepPerTimestamp = TimeSpan.FromSeconds(2) });
        rig.Plc.Set("Line1", "Speed", 1500.0);
        var ads = rig.Plc.AddWriter("cx-1");
        var result = await Run(rig, """
            local r = {}
            r.ok = plc.write('cx-1/nCommand', 7)
            r.flag = plc.write('cx-1/bFlag', true)
            local v, why = plc.write('cx-1/fParam[0]', 'x'); r.text = why
            v, why = plc.write('nCommand', 1); r.no_driver_part = why
            v, why = plc.write('cx-9/nCommand', 1); r.unknown = why
            v, why = plc.write('Line1/Speed', 1); r.opc = why
            r.request = plc.command('cx-1', 7, { 1.5, 2 })
            r.request_without_params = plc.command('cx-1', 8)
            v, why = plc.command('cx-1', 7, { 1, 2, 3, 4, 5 }); r.too_many = why
            v, why = plc.command('cx-1', 7, { 'a' }); r.not_number = why
            v, why = plc.command('cx-1'); r.no_command = why
            return r
            """, capabilities: new[] { "plc.write" });
        var json = ReturnedJson(result)!;
        Assert.True(json["ok"]!.GetValue<bool>());
        Assert.True(json["flag"]!.GetValue<bool>());
        Assert.Contains("takes a number", json["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("expected '<driver>/<member of stCommand>'", json["no_driver_part"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("unknown driver 'cx-9'", json["unknown"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("not supported by the agent's opcua driver", json["opc"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, json["request"]!.GetValue<double>());
        Assert.Equal(2, json["request_without_params"]!.GetValue<double>());
        Assert.Contains("at most 4 parameters", json["too_many"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("params[1] is not a number", json["not_number"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("expected a command number", json["no_command"]!.GetValue<string>(), StringComparison.Ordinal);

        // What reached the driver: the member path inside stCommand and the Lua value (number as double, boolean as bool).
        Assert.Equal(new (string, object?)[] { ("nCommand", 7.0), ("bFlag", true), ("fParam[0]", "string") }, ads.Writes.ToArray());
        Assert.Equal(new[] { "7: 1.5,2", "8: " }, ads.Commands.Select(c => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{c.Command}: {string.Join(",", c.Parameters.Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)))}")).ToArray());

        // One audit record per call that passed the capability gate, accepted or refused, with every field.
        var records = rig.Audit.Records.ToArray();
        Assert.Equal(11, records.Length);
        Assert.All(records, r => Assert.Equal("lua-test", r.PluginId));
        var first = records[0];
        Assert.Equal(("plc.write", "cx-1", "nCommand", "7", "accepted"), (first.Function, first.Driver, first.Symbol, first.Value, first.Outcome));
        Assert.Equal("MAIN.fbBridge.stCommand.nCommand", first.Target);
        Assert.Null(first.Reason);
        Assert.Equal(("refused", "\"x\""), (records[2].Outcome, records[2].Value));
        Assert.Equal(("cx-9", "refused"), (records[4].Driver, records[4].Outcome));
        Assert.Contains("opcua", records[5].Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(("plc.command", "stCommand", "command 7, params [1.5, 2]", "accepted", (uint?)1u),
            (records[6].Function, records[6].Symbol, records[6].Value, records[6].Outcome, records[6].RequestId));
        Assert.Equal("refused", records[8].Outcome);
    }

    [Fact]
    public async Task RefusedWrites_AreAuditedAtMostOncePerSecond_AndTheSameReasonOncePerMinute_TheRestCounted()
    {
        var time = new ManualTime();
        var rig = NewRig(time: time);
        rig.Plc.Set("Line1", "Speed", 1500.0);
        var ads = rig.Plc.AddWriter("cx-1");
        ads.OnWrite = member => { if (member.StartsWith("tick", StringComparison.Ordinal)) time.Advance(TimeSpan.FromSeconds(int.Parse(member[4..], System.Globalization.CultureInfo.InvariantCulture))); };
        var result = await Run(rig, """
            for i = 1, 3 do plc.write('Line1/Speed', 1) end   -- 1 record, 2 counted
            plc.write('cx-1/tick2', 1)                         -- accepted (carries 2); the clock moves 2 s
            plc.write('Line1/Speed', 1)                        -- same reason within a minute: counted
            plc.write('cx-1/tick61', 1)                        -- accepted (carries 1); the clock moves 61 s
            plc.write('Line1/Speed', 1)                        -- same reason after a minute: recorded
            plc.write('cx-9/x', 1)                             -- another reason within a second: counted
            plc.write('cx-1/tick0', 1)                         -- accepted (carries 1)
            return true
            """, capabilities: new[] { "plc.write" });
        Assert.True(result.Success, result.StandardError);
        var records = rig.Audit.Records.Select(r => $"{r.Outcome}:{r.Driver}:{r.SuppressedRefusals}").ToArray();
        Assert.Equal(new[] { "refused:Line1:0", "accepted:cx-1:2", "accepted:cx-1:1", "refused:Line1:0", "accepted:cx-1:1" }, records);
    }

    [Fact]
    public async Task PlcWrite_WithoutAnAuditPath_IsRefused_AndNothingIsWritten()
    {
        var rig = NewRig(audit: false);
        var ads = rig.Plc.AddWriter("cx-1");
        var result = await Run(rig, """
            local r = {}
            local v, why = plc.write('cx-1/nCommand', 7); r.write = why
            v, why = plc.command('cx-1', 7); r.command = why
            return r
            """, capabilities: new[] { "plc.write" });
        var json = ReturnedJson(result)!;
        Assert.Contains("no audit path", json["write"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("no audit path", json["command"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(ads.Writes);
        Assert.Empty(ads.Commands);

        // An audit path that cannot store a record right now (no machine identity yet) refuses the same way.
        var noIdentity = NewRig();
        noIdentity.Audit.CannotRecord = "the agent has no machine identity yet, so the write could not be audited";
        var writer = noIdentity.Plc.AddWriter("cx-1");
        var refused = ReturnedJson(await Run(noIdentity, "local v, why = plc.write('cx-1/nCommand', 7); return { why = why }", capabilities: new[] { "plc.write" }))!;
        Assert.Contains("no machine identity", refused["why"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(writer.Writes);
        Assert.Empty(noIdentity.Audit.Records);
    }

    [Fact]
    public async Task PlcWrite_IsRateLimited_AndTheRateLimitedRefusalsAreAuditedOncePerSecondAndCounted()
    {
        var time = new ManualTime();
        var rig = NewRig(time: time);
        var ads = rig.Plc.AddWriter("cx-1");
        // The clock stands still, so only the burst is available. The first rate-limited refusal arms the clock to move
        // one second at the script's next time.now() (between its two loops), which refills 5 tokens.
        rig.Audit.OnRecord = record =>
        {
            if (record.Reason?.Contains("rate limit", StringComparison.Ordinal) == true) time.AdvanceAtNextUtcNow(TimeSpan.FromSeconds(1));
        };
        var result = await Run(rig, """
            local function burst(n)
              local accepted, limited = 0, 0
              for i = 1, n do
                local ok, why = plc.write('cx-1/nCommand', i)
                if ok then accepted = accepted + 1 elseif why:find('rate limit') then limited = limited + 1 end
              end
              return { accepted = accepted, limited = limited }
            end
            local first = burst(30)
            time.now()
            return { first = first, second = burst(1) }
            """, capabilities: new[] { "plc.write" });
        var json = ReturnedJson(result)!;
        Assert.Equal(20, json["first"]!["accepted"]!.GetValue<double>()); // the burst
        Assert.Equal(10, json["first"]!["limited"]!.GetValue<double>());
        Assert.Equal(1, json["second"]!["accepted"]!.GetValue<double>());
        Assert.Equal(21, ads.Writes.Count);

        var records = rig.Audit.Records.ToArray();
        Assert.Equal(22, records.Length); // 20 accepted, the first rate-limited refusal, the accepted write after the refill
        Assert.Equal("refused", records[20].Outcome);
        Assert.Contains("rate limit", records[20].Reason, StringComparison.Ordinal);
        Assert.Equal("accepted", records[21].Outcome);
        Assert.Equal(9, records[21].SuppressedRefusals); // the other 9 refusals, counted into the next record
    }
}

/// <summary>A PLC driver host whose values the test sets.</summary>
internal sealed class FakePlcHost : IPlcDriverHost
{
    private readonly ConcurrentDictionary<string, FakePlcDriver> _drivers = new(StringComparer.Ordinal);

    public void Set(string driver, string field, object? value, bool good = true) =>
        _drivers.GetOrAdd(driver, name => new FakePlcDriver(name)).Set(field, value, good);

    private readonly ConcurrentDictionary<string, FakeWritingPlcDriver> _writers = new(StringComparer.Ordinal);

    /// <summary>Adds an ADS-like driver that can write (<see cref="IPlcWriter"/>).</summary>
    public FakeWritingPlcDriver AddWriter(string name) => _writers.GetOrAdd(name, n => new FakeWritingPlcDriver(n));

    public IReadOnlyList<IPlcDriver> Drivers => _drivers.Values.Cast<IPlcDriver>().Concat(_writers.Values)
        .OrderBy(d => d.Config.Name, StringComparer.Ordinal).ToList();

    public IReadOnlyList<PlcDriverHealth> GetHealth() => Drivers.Select(d => d.GetHealth()).ToList();
}

internal sealed class FakePlcDriver : IPlcDriver
{
    private readonly ConcurrentDictionary<string, PlcPointSample> _values = new(StringComparer.Ordinal);

    public FakePlcDriver(string name) => Config = new PlcDriverConfig { Name = name, Kind = PlcDriverKinds.OpcUa, Endpoint = "opc.tcp://plc:4840" };

    public PlcDriverConfig Config { get; }
    public IReadOnlyDictionary<string, PlcPointSample> Values => _values;

    public void Set(string field, object? value, bool good) => _values[field] = new PlcPointSample(field, value, good, DateTimeOffset.UtcNow);

    public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PlcDriverHealth GetHealth() => new()
    {
        Name = Config.Name,
        Kind = Config.Kind,
        Endpoint = Config.Endpoint,
        State = "Connected",
        Connected = true,
        PointsConfigured = _values.Count,
        PointsGood = _values.Values.Count(v => v.IsGood)
    };

    public void RecordPublished(DateTimeOffset at) { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// An ADS-like driver for the Lua layer: accepts a number or a boolean for any member and every command (request ids
/// 1, 2, ...), refuses anything else the way AdsWriteValueConverter does. The driver's own checks are covered in
/// AdsPlcDriverTests.
/// </summary>
internal sealed class FakeWritingPlcDriver : IPlcDriver, IPlcWriter
{
    private uint _requestId;

    public FakeWritingPlcDriver(string name) => Config = new PlcDriverConfig
    {
        Name = name,
        Kind = PlcDriverKinds.Ads,
        Endpoint = "5.80.201.44.1.1:851",
        Ads = new AdsDriverOptions { BridgeInstance = "MAIN.fbBridge" }
    };

    public ConcurrentQueue<(string Member, object? Value)> Writes { get; } = new();
    public ConcurrentQueue<(double Command, IReadOnlyList<double> Parameters)> Commands { get; } = new();
    public Action<string>? OnWrite { get; set; }

    public PlcDriverConfig Config { get; }
    public IReadOnlyDictionary<string, PlcPointSample> Values { get; } = new Dictionary<string, PlcPointSample>();

    public Task<PlcWriteResult> WriteCommandMemberAsync(string memberPath, object? value, CancellationToken cancellationToken)
    {
        Writes.Enqueue((memberPath, value));
        OnWrite?.Invoke(memberPath);
        string target = "MAIN.fbBridge.stCommand." + memberPath;
        return Task.FromResult(value is double or bool ? new PlcWriteResult(true, true, null, target) : PlcWriteResult.Refused($"{target}: a UDINT takes a number", target));
    }

    public Task<PlcWriteResult> SendCommandAsync(double command, IReadOnlyList<double> parameters, CancellationToken cancellationToken)
    {
        Commands.Enqueue((command, parameters.ToList()));
        return Task.FromResult(new PlcWriteResult(true, true, null, "MAIN.fbBridge.stCommand", ++_requestId));
    }

    public Task RunAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public PlcDriverHealth GetHealth() => new() { Name = Config.Name, Kind = Config.Kind, Endpoint = Config.Endpoint, State = "Connected", Connected = true };

    public void RecordPublished(DateTimeOffset at) { }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>Collects the audit records of PLC writes.</summary>
internal sealed class FakePlcWriteAudit : IPlcWriteAudit
{
    public ConcurrentQueue<PlcWriteAuditRecord> Records { get; } = new();
    public Action<PlcWriteAuditRecord>? OnRecord { get; set; }
    /// <summary>When set, the audit cannot record (e.g. no machine identity yet) and says this.</summary>
    public string? CannotRecord { get; set; }

    public bool CanRecord(out string? reason)
    {
        reason = CannotRecord;
        return reason == null;
    }

    public bool Record(PlcWriteAuditRecord record)
    {
        Records.Enqueue(record);
        OnRecord?.Invoke(record);
        return true;
    }
}

/// <summary>A clock that moves only when the test says so.</summary>
internal sealed class ManualTime : TimeProvider
{
    private long _ticks;
    private long _pendingTicks;
    private DateTimeOffset _utc = DateTimeOffset.Parse("2026-11-25T10:00:00Z", global::System.Globalization.CultureInfo.InvariantCulture);

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _ticks, by.Ticks);
        _utc += by;
    }

    /// <summary>Moves the clock by <paramref name="by"/> the next time someone reads the wall clock.</summary>
    public void AdvanceAtNextUtcNow(TimeSpan by) => Interlocked.Exchange(ref _pendingTicks, by.Ticks);

    /// <summary>When set, every reading of the monotonic clock moves it on by this much.</summary>
    public TimeSpan StepPerTimestamp { get; init; }

    public override long GetTimestamp() => StepPerTimestamp > TimeSpan.Zero ? Interlocked.Add(ref _ticks, StepPerTimestamp.Ticks) : Interlocked.Read(ref _ticks);
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        long pending = Interlocked.Exchange(ref _pendingTicks, 0);
        if (pending != 0) Advance(TimeSpan.FromTicks(pending));
        return _utc;
    }
}
