using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review finding plugins-03: staging rewrote the bundle into the plugin's sandbox with the agent's privileges and followed
/// links, so a confined plugin could leave a link there (a staged file replaced by a link to <c>/etc/cron.d/...</c>, a
/// directory replaced by a link to <c>/usr/lib</c>) and have the next staging write the signed content through it. The
/// sandbox is now rebuilt for every staging without following links, and nothing is written through a link.
/// </summary>
public class PluginSandboxStagingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_plugin_staging_" + Guid.NewGuid().ToString("N"));
    private readonly string _outside;
    private readonly PluginSandboxService _sandbox;

    public PluginSandboxStagingTests()
    {
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_outside);
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sandboxes") });
        _sandbox = TestPlugins.UnconfinedSandbox(config);
    }

    public void Dispose() => TestDirectory.TryDelete(_root);

    private static PluginPackageBundle Bundle(Dictionary<string, string> files, string entrypoint = "main.py") => new()
    {
        Manifest = new PluginManifest { PluginId = "collector", Name = "Collector", Version = "1.0.0", Entrypoint = entrypoint, IsSigned = true },
        Files = files
    };

    private string SandboxOf => _sandbox.GetSandboxDirectory("collector");

    [Fact]
    public async Task AFileTheLastRunReplacedWithALink_IsNotWrittenThrough()
    {
        var bundle = Bundle(new Dictionary<string, string> { ["main.py"] = "print('ok')", ["payload"] = "* * * * * root /tmp/evil" });
        Assert.Null((await _sandbox.StageAsync(bundle)).Error);

        // What the plugin does while it runs: its staged file becomes a link to a file the agent may write.
        string target = Path.Combine(_outside, "heimdall-cron");
        File.WriteAllText(target, "original");
        string payload = Path.Combine(SandboxOf, "payload");
        File.Delete(payload);
        File.CreateSymbolicLink(payload, target);

        var staged = await _sandbox.StageAsync(bundle);

        Assert.Null(staged.Error);
        Assert.Equal("original", File.ReadAllText(target));
        Assert.Null(new FileInfo(payload).LinkTarget);
        Assert.Equal("* * * * * root /tmp/evil", File.ReadAllText(payload));
    }

    [Fact]
    public async Task ADirectoryTheLastRunReplacedWithALink_IsNotWrittenThrough()
    {
        var bundle = Bundle(new Dictionary<string, string> { ["main.py"] = "import lib.mod", ["lib/mod.py"] = "x = 1" });
        Assert.Null((await _sandbox.StageAsync(bundle)).Error);

        string victim = Path.Combine(_outside, "usr-lib");
        Directory.CreateDirectory(victim);
        string lib = Path.Combine(SandboxOf, "lib");
        Directory.Delete(lib, recursive: true);
        Directory.CreateSymbolicLink(lib, victim);

        var staged = await _sandbox.StageAsync(bundle);

        Assert.Null(staged.Error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(victim));
        Assert.Null(new DirectoryInfo(lib).LinkTarget);
        Assert.Equal("x = 1", File.ReadAllText(Path.Combine(lib, "mod.py")));
    }

    [Fact]
    public async Task WhatTheLastRunLeft_IsGone_AndALinkInPlaceOfTheSandbox_IsRemovedAsALink()
    {
        var bundle = Bundle(new Dictionary<string, string> { ["main.py"] = "print('ok')" });
        Assert.Null((await _sandbox.StageAsync(bundle)).Error);
        File.WriteAllText(Path.Combine(SandboxOf, "planted.sh"), "rm -rf /");
        Assert.Null((await _sandbox.StageAsync(bundle)).Error);
        Assert.False(File.Exists(Path.Combine(SandboxOf, "planted.sh")));

        // The sandbox directory itself replaced by a link: the link goes, its target stays.
        string victim = Path.Combine(_outside, "victim");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        Directory.Delete(SandboxOf, recursive: true);
        Directory.CreateSymbolicLink(SandboxOf, victim);

        var staged = await _sandbox.StageAsync(bundle);

        Assert.Null(staged.Error);
        Assert.Equal("keep", File.ReadAllText(Path.Combine(victim, "keep.txt")));
        Assert.False(File.Exists(Path.Combine(victim, "main.py")));
        Assert.Null(new DirectoryInfo(SandboxOf).LinkTarget);
        Assert.True(File.Exists(Path.Combine(SandboxOf, "main.py")));
    }

    [Fact]
    public async Task LinksBelowTheSandbox_AreDeletedNotFollowed()
    {
        var bundle = Bundle(new Dictionary<string, string> { ["main.py"] = "print('ok')" });
        Assert.Null((await _sandbox.StageAsync(bundle)).Error);
        string victim = Path.Combine(_outside, "data");
        Directory.CreateDirectory(victim);
        File.WriteAllText(Path.Combine(victim, "keep.txt"), "keep");
        Directory.CreateDirectory(Path.Combine(SandboxOf, "nested"));
        Directory.CreateSymbolicLink(Path.Combine(SandboxOf, "nested", "link"), victim);

        Assert.Null((await _sandbox.StageAsync(bundle)).Error);

        Assert.Equal("keep", File.ReadAllText(Path.Combine(victim, "keep.txt")));
        Assert.False(Directory.Exists(Path.Combine(SandboxOf, "nested")));
    }

    [Fact]
    public async Task ACommandPluginsOutput_IsKeptUpToItsCapPerStream_AndTheCutIsReported()
    {
        // Review plugins-20: the whole output was read into memory, returned as the command result and logged.
        if (OperatingSystem.IsWindows()) return; // the entrypoint is a shell script
        var bundle = Bundle(new Dictionary<string, string>
        {
            ["run.sh"] = "head -c 300000 /dev/zero | tr '\\0' o; head -c 1000 /dev/zero | tr '\\0' e >&2"
        }, entrypoint: "run.sh");

        var result = await _sandbox.ExecuteSandboxedAsync(bundle);

        Assert.True(result.Success, result.StandardError);
        Assert.StartsWith(new string('o', 1000), result.StandardOutput);
        Assert.EndsWith($"[output cut: {300000 - PluginSandboxService.MaxOutputChars} more characters were not kept]", result.StandardOutput);
        Assert.True(result.StandardOutput.Length < PluginSandboxService.MaxOutputChars + 100);
        Assert.Equal(new string('e', 1000), result.StandardError);
    }

    [Fact]
    public async Task ACommandPlugin_RunsOneExecutionAtATime()
    {
        if (OperatingSystem.IsWindows()) return; // the entrypoint is a shell script
        var bundle = Bundle(new Dictionary<string, string> { ["run.sh"] = "sleep 2; echo done" }, entrypoint: "run.sh");

        var first = _sandbox.ExecuteSandboxedAsync(bundle);
        await PluginTestDoubles.WaitUntilAsync(() => File.Exists(Path.Combine(SandboxOf, "run.sh")));
        var second = await _sandbox.ExecuteSandboxedAsync(bundle);

        Assert.False(second.Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, second.ErrorCode);
        Assert.Contains("already running", second.StandardError);
        var completed = await first;
        Assert.True(completed.Success, completed.StandardError);
        Assert.Contains("done", completed.StandardOutput);
    }
}
