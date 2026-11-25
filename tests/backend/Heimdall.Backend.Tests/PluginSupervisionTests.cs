using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.CommandHandling;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Heimdall.Backend.Tests.PluginTestDoubles;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Service plugin supervision: start / stop / restart, restart with exponential back-off after crashes,
/// crash-loop limit, hang detection by health checks, restart policies; the plugin host's reconcile
/// (enable / disable / configuration change / uninstall / operator stop) and the process runtime.
/// </summary>
public class PluginSupervisionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_plugin_sup_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirectory.TryDelete(_root);

    [Fact]
    public void Backoff_DoublesPerConsecutiveFailure_UpToTheMaximum()
    {
        var options = new PluginSupervisorOptions { BackoffBase = TimeSpan.FromSeconds(2), BackoffMax = TimeSpan.FromSeconds(30) };
        var delays = Enumerable.Range(1, 6).Select(n => options.BackoffFor(n).TotalSeconds).ToArray();
        Assert.Equal(new double[] { 2, 4, 8, 16, 30, 30 }, delays);
        Assert.Equal(TimeSpan.FromSeconds(30), options.BackoffFor(500));
    }

    [Fact]
    public async Task StartStopRestart_RunAndCancelTheRuntime()
    {
        var factory = new FakeRuntimeFactory();
        await using var supervised = new SupervisedPlugin("p", factory.Create, FastOptions(), NullLogger.Instance);

        supervised.Start();
        await WaitUntilAsync(() => factory.Last?.Started == true);
        Assert.Equal(PluginRunState.Running, supervised.Snapshot.State);
        supervised.Start(); // idempotent
        Assert.Single(factory.Created);

        await supervised.RestartAsync();
        await WaitUntilAsync(() => factory.Created.Count == 2 && factory.Last!.Started);
        Assert.True(factory.Created.First().Cancelled);
        Assert.Equal(1, supervised.Snapshot.Restarts);

        await supervised.StopAsync();
        Assert.True(factory.Last!.Cancelled);
        Assert.Equal(PluginRunState.Stopped, supervised.Snapshot.State);
        Assert.False(supervised.IsActive);
    }

    [Fact]
    public async Task Crashes_AreRestartedWithBackoff_AndCounted()
    {
        var factory = new FakeRuntimeFactory();
        await using var supervised = new SupervisedPlugin("p", factory.Create, FastOptions(), NullLogger.Instance);
        supervised.Start();

        for (int i = 1; i <= 3; i++)
        {
            await WaitUntilAsync(() => factory.Created.Count == i && factory.Last!.Started);
            factory.Last!.Crash(new InvalidOperationException($"boom {i}"));
        }
        await WaitUntilAsync(() => factory.Created.Count == 4 && factory.Last!.Started);

        var snapshot = supervised.Snapshot;
        Assert.Equal(PluginRunState.Running, snapshot.State);
        Assert.Equal(3, snapshot.Restarts);
        Assert.Equal(3, snapshot.ConsecutiveFailures);
        Assert.Equal("boom 3", snapshot.LastError);
    }

    [Fact]
    public async Task BackingOff_IsReportedWithTheNextRestartTime()
    {
        var factory = new FakeRuntimeFactory();
        var options = FastOptions() with { BackoffBase = TimeSpan.FromSeconds(30), BackoffMax = TimeSpan.FromSeconds(30) };
        await using var supervised = new SupervisedPlugin("p", factory.Create, options, NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => factory.Last?.Started == true);
        factory.Last!.Crash(new PluginExitedException(3));

        await WaitUntilAsync(() => supervised.Snapshot.State == PluginRunState.BackingOff);
        var snapshot = supervised.Snapshot;
        Assert.Equal(3, snapshot.LastExitCode);
        Assert.NotNull(snapshot.NextRestartUtc);
        Assert.InRange((snapshot.NextRestartUtc!.Value - DateTimeOffset.UtcNow).TotalSeconds, 20, 31);
        Assert.Single(factory.Created);

        // Stopping during the back-off ends it without another start.
        await supervised.StopAsync();
        Assert.Equal(PluginRunState.Stopped, supervised.Snapshot.State);
        Assert.Single(factory.Created);
    }

    [Fact]
    public async Task CrashLoop_IsGivenUpAfterMaxConsecutiveFailures_AndStartClearsIt()
    {
        var factory = new FakeRuntimeFactory { Configure = r => r.Crash(new InvalidOperationException("bad config file")) };
        var options = FastOptions() with { MaxConsecutiveFailures = 3 };
        await using var supervised = new SupervisedPlugin("p", factory.Create, options, NullLogger.Instance);
        supervised.Start();

        await WaitUntilAsync(() => supervised.Snapshot.State == PluginRunState.Failed);
        Assert.Equal(3, factory.Created.Count);
        Assert.Contains("Crash loop", supervised.Snapshot.Detail);

        factory.Configure = null;
        supervised.Start();
        await WaitUntilAsync(() => factory.Created.Count == 4 && factory.Last!.Started);
        Assert.Equal(PluginRunState.Running, supervised.Snapshot.State);
        Assert.Equal(0, supervised.Snapshot.ConsecutiveFailures);
    }

    [Fact]
    public async Task Hang_FailedHealthChecks_RestartTheInstance()
    {
        var factory = new FakeRuntimeFactory();
        await using var supervised = new SupervisedPlugin("p", factory.Create, FastOptions(), NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => factory.Last?.Started == true);
        var first = factory.Last!;
        await WaitUntilAsync(() => supervised.Snapshot.Health == PluginHealthState.Healthy);

        first.Health = PluginHealth.Unhealthy("not answering");
        await WaitUntilAsync(() => factory.Created.Count == 2 && factory.Last!.Started);

        Assert.True(first.Cancelled);
        Assert.Contains("hung", supervised.Snapshot.LastError);
        Assert.Equal(1, supervised.Snapshot.Restarts);
    }

    [Theory]
    [InlineData(PluginRestartPolicies.OnFailure, false, PluginRunState.Stopped, 1)]
    [InlineData(PluginRestartPolicies.OnFailure, true, PluginRunState.Running, 2)]
    [InlineData(PluginRestartPolicies.Never, true, PluginRunState.Failed, 1)]
    [InlineData(PluginRestartPolicies.Always, false, PluginRunState.Running, 2)]
    public async Task RestartPolicy_DecidesWhatHappensAfterAnExit(string policy, bool crash, PluginRunState expected, int expectedStarts)
    {
        var factory = new FakeRuntimeFactory();
        await using var supervised = new SupervisedPlugin("p", factory.Create, FastOptions(policy), NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => factory.Last?.Started == true);
        if (crash) factory.Last!.Crash(new InvalidOperationException("x"));
        else factory.Last!.ExitCleanly();

        await WaitUntilAsync(() => factory.Created.Count == expectedStarts && supervised.Snapshot.State == expected
                                   && (expected != PluginRunState.Running || factory.Last!.Started));
        await Task.Delay(150);
        Assert.Equal(expectedStarts, factory.Created.Count);
    }

    [Fact]
    public async Task RuntimeThatCannotBeCreated_IsFailed_WithoutRetries()
    {
        int attempts = 0;
        await using var supervised = new SupervisedPlugin("p", () => { attempts++; throw new InvalidOperationException("baseUrl is required"); }, FastOptions(), NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => supervised.Snapshot.State == PluginRunState.Failed);
        await Task.Delay(100);
        Assert.Equal(1, attempts);
        Assert.Equal("baseUrl is required", supervised.Snapshot.Detail);
    }

    // ---------------------------------------------------------------- health check intervals (review plugins-13)

    [Fact]
    public async Task AHugeHealthCheckInterval_NeitherEndsTheSupervision_NorLeavesAStaleRunningState()
    {
        // A year-long interval made Task.Delay throw in the health task; the crash that followed was never restarted
        // and the plugin stayed "Running".
        var factory = new FakeRuntimeFactory();
        var options = FastOptions() with { HealthCheckInterval = TimeSpan.FromDays(365) };
        await using var supervised = new SupervisedPlugin("p", factory.Create, options, NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => factory.Last?.Started == true);

        factory.Last!.Crash(new InvalidOperationException("boom"));

        await WaitUntilAsync(() => factory.Created.Count == 2 && factory.Last!.Started, because: "restarted after the crash");
        Assert.True(supervised.IsActive);
        Assert.Equal(PluginRunState.Running, supervised.Snapshot.State);
    }

    [Fact]
    public void ServiceManifests_WithHealthSettingsOutsideTheirRange_AreRefused()
    {
        var manifest = new PluginManifest
        {
            PluginId = "svc",
            Version = "1.0.0",
            Entrypoint = "run.sh",
            ManifestSchemaVersion = 2,
            Kind = PluginKinds.Service,
            Service = new PluginServiceOptions { HealthCheckIntervalSeconds = 31_536_000 }
        };
        Assert.Contains(PluginManifestRules.Validate(manifest), p => p.Contains("HealthCheckIntervalSeconds"));
        Assert.Contains(PluginManifestRules.Validate(manifest with { Service = new PluginServiceOptions { UnhealthyThreshold = -1 } }), p => p.Contains("UnhealthyThreshold"));
        Assert.Empty(PluginManifestRules.Validate(manifest with { Service = new PluginServiceOptions { HealthCheckIntervalSeconds = PluginManifestRules.MaxHealthCheckIntervalSeconds, UnhealthyThreshold = 5 } }));
    }

    // ---------------------------------------------------------------- killing a process tree (review plugins-21)

    [Fact]
    public void KillingATree_ThatCannotBeEndedWhole_FallsBackToTheRoot_AndNeverThrows()
    {
        // Process.Kill(true) reports a descendant it could not end as an AggregateException; on the execution timeout's
        // timer thread that ended the agent.
        var calls = new List<string>();
        var failures = new List<Exception>();
        PluginProcessKill.Kill(() => false,
            () => { calls.Add("tree"); throw new AggregateException("Not all processes in the process tree could be terminated.", new System.ComponentModel.Win32Exception(1)); },
            () => calls.Add("root"), failures.Add);
        Assert.Equal(new[] { "tree", "root" }, calls);
        Assert.IsType<AggregateException>(Assert.Single(failures));

        // The root cannot be killed either: still nothing escapes.
        failures.Clear();
        PluginProcessKill.Kill(() => false, () => throw new AggregateException(), () => throw new System.ComponentModel.Win32Exception(5), failures.Add);
        Assert.Equal(2, failures.Count);

        // Exited meanwhile, or never running: nothing more is done.
        calls.Clear();
        PluginProcessKill.Kill(() => false, () => throw new InvalidOperationException("No process is associated with this object."), () => calls.Add("root"));
        PluginProcessKill.Kill(() => true, () => calls.Add("tree"), () => calls.Add("root"));
        Assert.Empty(calls);
    }

    [Fact]
    public void KillingTheLocalServiceBrowser_CatchesEverything_AndFallsBackToItsHandle()
    {
        // Follow-up service-account-kill: WindowsServiceAccountProcess killed the tree by process id and caught only
        // ArgumentException, InvalidOperationException and Win32Exception, so the AggregateException of a descendant it
        // could not end escaped (the gap review plugins-21 closed for the other plugin processes).
        var calls = new List<string>();
        var failures = new List<Exception>();
        PluginProcessKill.KillById(4711, () => false,
            id => { calls.Add($"tree {id}"); throw new AggregateException("Not all processes in the process tree could be terminated.", new System.ComponentModel.Win32Exception(5)); },
            () => calls.Add("root by handle"), failures.Add);
        Assert.Equal(new[] { "tree 4711", "root by handle" }, calls);
        Assert.IsType<AggregateException>(Assert.Single(failures));

        // Access denied on the tree, then TerminateProcess fails too: both reported, nothing thrown.
        failures.Clear();
        PluginProcessKill.KillById(4711, () => false, _ => throw new System.ComponentModel.Win32Exception(5),
            () => throw new System.ComponentModel.Win32Exception(5, "TerminateProcess of the LocalService process failed."), failures.Add);
        Assert.Equal(2, failures.Count);

        // Something else entirely (not one of the exceptions the old code named) is caught as well.
        failures.Clear();
        calls.Clear();
        PluginProcessKill.KillById(4711, () => false, _ => throw new NotSupportedException("odd"), () => calls.Add("root by handle"), failures.Add);
        Assert.Equal(new[] { "root by handle" }, calls);
        Assert.IsType<NotSupportedException>(Assert.Single(failures));

        // The id names no process any more (GetProcessById: ArgumentException), or it has exited: nothing more, no report.
        failures.Clear();
        calls.Clear();
        PluginProcessKill.KillById(4711, () => false, _ => throw new ArgumentException("Process with an Id of 4711 is not running."), () => calls.Add("root by handle"), failures.Add);
        PluginProcessKill.KillById(4711, () => true, id => calls.Add($"tree {id}"), () => calls.Add("root by handle"), failures.Add);
        Assert.Empty(calls);
        Assert.Empty(failures);
    }

    [Fact]
    public void TheLocalServiceProcess_KillsThroughKillById()
    {
        var source = File.ReadAllText(Path.Combine(RepoRoot(), "src", "agent", "Heimdall.Agent.Daemon", "Infrastructure", "Plugins", "WindowsServiceAccountProcess.cs"));
        Assert.Contains("PluginProcessKill.KillById(Id, () => HasExited", source);
        Assert.DoesNotContain("catch (Win32Exception)", source);
    }

    // ---------------------------------------------------------------- operator commands and the reconcile (follow-up host-reconcile-race)

    /// <summary>A run whose stop waits for <see cref="StopGate"/> (the first one) or ends at once (later ones).</summary>
    private sealed class GatedStopRuntime : IPluginRuntime
    {
        public TaskCompletionSource StopGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Interval { get; init; }
        public volatile bool Started, StopRequested, Ended;

        public async Task RunAsync(CancellationToken stoppingToken)
        {
            Started = true;
            try
            {
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                StopRequested = true;
                await StopGate.Task;
                Ended = true;
                throw;
            }
        }

        public Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken) => Task.FromResult(PluginHealth.Healthy);
    }

    private sealed class GatedBuiltIn : IBuiltInPlugin
    {
        public PluginManifest Manifest { get; } = new FakeBuiltInPlugin("gated").Manifest;
        public bool EnabledByDefault => true;
        public List<GatedStopRuntime> Runtimes { get; } = new();

        public IPluginRuntime CreateRuntime(PluginContext context)
        {
            lock (Runtimes)
            {
                var runtime = new GatedStopRuntime { Interval = (int)context.Configuration["interval"]! };
                if (Runtimes.Count > 0) runtime.StopGate.TrySetResult(); // only the first stops slowly
                Runtimes.Add(runtime);
                return runtime;
            }
        }

        public GatedStopRuntime[] Snapshot() { lock (Runtimes) return Runtimes.ToArray(); }
    }

    /// <summary>
    /// A changed configuration makes the reconcile replace the plugin's entry; its old instance stops slowly. Returns the
    /// pass, started and inside its stop of the old instance, while it holds the reconcile lock.
    /// </summary>
    private async Task<(PluginHost Host, GatedBuiltIn Plugin, Task Pass)> ReplacingAsync()
    {
        var plugin = new GatedBuiltIn();
        var (host, manager, _) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Snapshot().FirstOrDefault()?.Started == true);
        Assert.True((await manager.ConfigureAsync("gated", null, new JsonObject { ["interval"] = 9 })).Success);
        var pass = host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Snapshot()[0].StopRequested);
        return (host, plugin, pass);
    }

    [Fact]
    public async Task OperatorRestart_RacingAReconcileThatReplacesThePlugin_LeavesOneInstance_OfTheNewEntry()
    {
        // The restart took the entry the pass was replacing and restarted that old supervisor: it ran on next to the new
        // one, or kept the old entry in place.
        var (host, plugin, pass) = await ReplacingAsync();
        var restart = host.RestartAsync("gated");
        await Task.Delay(100);
        Assert.False(restart.IsCompleted); // waits for the pass
        plugin.Snapshot()[0].StopGate.TrySetResult();
        await pass;
        Assert.True((await restart).Success);

        await WaitUntilAsync(() => host.GetRuntime("gated") is GatedStopRuntime { Started: true, Ended: false });
        var runtimes = plugin.Snapshot();
        Assert.True(runtimes[0].Ended); // the old instance
        var running = Assert.Single(runtimes, r => r.Started && !r.Ended);
        Assert.Same(running, host.GetRuntime("gated"));
        Assert.Equal(9, running.Interval);
        // The entry is the replaced one: a later pass finds nothing to replace, and no other instance starts meanwhile.
        await host.ReconcileAsync();
        await Task.Delay(200);
        Assert.Same(running, host.GetRuntime("gated"));
        Assert.Single(plugin.Snapshot(), r => r.Started && !r.Ended);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task OperatorStop_RacingAReconcileThatReplacesThePlugin_LeavesNothingRunning()
    {
        // The stop ended the old instance while the pass, which had read "not stopped by the operator", started the new one.
        var (host, plugin, pass) = await ReplacingAsync();
        var stop = host.StopAsync("gated");
        await Task.Delay(100);
        Assert.False(stop.IsCompleted);
        plugin.Snapshot()[0].StopGate.TrySetResult();
        await pass;
        Assert.True((await stop).Success);

        Assert.DoesNotContain(plugin.Snapshot(), r => r.Started && !r.Ended);
        Assert.Equal(PluginRunState.Stopped, host.GetStatus("gated")!.State);
        await host.ReconcileAsync(); // and a later pass leaves it stopped
        Assert.DoesNotContain(plugin.Snapshot(), r => r.Started && !r.Ended);
        await host.StopAllAsync();
    }

    // ---------------------------------------------------------------- stop timeout (review main-24)

    /// <summary>A run that ignores its cancellation; <see cref="Kill"/> ends it unless it is unkillable.</summary>
    private sealed class StubbornRuntime : IPluginRuntime
    {
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _kills;
        public bool Unkillable { get; init; }
        public volatile bool Started;
        public int Kills => _kills;

        public Task RunAsync(CancellationToken stoppingToken)
        {
            Started = true;
            return _ended.Task;
        }

        public Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken) => Task.FromResult(PluginHealth.Healthy);

        public void Kill()
        {
            Interlocked.Increment(ref _kills);
            if (!Unkillable) _ended.TrySetResult();
        }

        public void End() => _ended.TrySetResult();
    }

    /// <summary>A built-in service plugin whose first instance cannot be stopped or killed.</summary>
    private sealed class StubbornBuiltIn : IBuiltInPlugin
    {
        public PluginManifest Manifest { get; } = new FakeBuiltInPlugin("stubborn").Manifest;
        public bool EnabledByDefault => true;
        public List<StubbornRuntime> Runtimes { get; } = new();

        public IPluginRuntime CreateRuntime(PluginContext context)
        {
            var runtime = new StubbornRuntime { Unkillable = Runtimes.Count == 0 };
            lock (Runtimes) Runtimes.Add(runtime);
            return runtime;
        }
    }

    private static PluginSupervisorOptions QuickStop(string policy = PluginRestartPolicies.Always) =>
        FastOptions(policy) with { StopTimeout = TimeSpan.FromMilliseconds(150), KillTimeout = TimeSpan.FromMilliseconds(150) };

    [Fact]
    public async Task Stop_KillsARunThatOutlivesTheStopTimeout_AndReportsStoppedOnceItEnded()
    {
        var runtime = new StubbornRuntime();
        await using var supervised = new SupervisedPlugin("p", () => runtime, QuickStop(), NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => runtime.Started);

        await supervised.StopAsync("Stopped on request.");

        Assert.Equal(1, runtime.Kills);
        Assert.False(supervised.IsActive);
        Assert.Equal((PluginRunState.Stopped, "Stopped on request."), (supervised.Snapshot.State, supervised.Snapshot.Detail));
    }

    [Fact]
    public async Task ARunThatSurvivesTheKill_StaysStopping_AndIsNeverStartedTwice()
    {
        var runtimes = new List<StubbornRuntime>();
        IPluginRuntime Create()
        {
            var runtime = new StubbornRuntime { Unkillable = runtimes.Count == 0 };
            lock (runtimes) runtimes.Add(runtime);
            return runtime;
        }
        await using var supervised = new SupervisedPlugin("p", Create, QuickStop(), NullLogger.Instance);
        supervised.Start();
        await WaitUntilAsync(() => runtimes.Count == 1 && runtimes[0].Started);

        await supervised.StopAsync();
        Assert.True(supervised.IsActive);
        Assert.Equal(PluginRunState.Stopping, supervised.Snapshot.State);
        supervised.Start();
        Assert.False(await supervised.RestartAsync());
        await Task.Delay(100);
        Assert.Single(runtimes);

        runtimes[0].End();
        await WaitUntilAsync(() => !supervised.IsActive);
        Assert.Equal(PluginRunState.Stopped, supervised.Snapshot.State);
        supervised.Start();
        await WaitUntilAsync(() => runtimes.Count == 2 && runtimes[1].Started);
        await supervised.StopAsync();
    }

    [Fact]
    public async Task Host_StartsAChangedPlugin_OnlyOnceTheOldInstanceHasEnded()
    {
        var plugin = new StubbornBuiltIn();
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") });
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, builtInPlugins: new IBuiltInPlugin[] { plugin }, agentVersion: "2.0.0");
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance,
            new FakeProcessLauncher(), dataRoot: Path.Combine(_root, "data"), tuneOptions: o => QuickStop(o.RestartPolicy));
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Runtimes.Count == 1 && plugin.Runtimes[0].Started);

        Assert.True((await manager.ConfigureAsync("stubborn", null, new JsonObject { ["interval"] = 9 })).Success);
        await host.ReconcileAsync();
        await host.ReconcileAsync();
        Assert.Single(plugin.Runtimes);   // the old instance did not end: no second one next to it
        Assert.Equal(PluginRunState.Stopping, host.GetStatus("stubborn")!.State);
        var restart = await host.RestartAsync("stubborn");
        Assert.False(restart.Success);

        plugin.Runtimes[0].End();
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Runtimes.Count == 2 && plugin.Runtimes[1].Started, because: "started once the old one ended");
        Assert.Equal(PluginRunState.Running, host.GetStatus("stubborn")!.State);
        await host.StopAllAsync();
    }

    // ---------------------------------------------------------------- plugin host

    private (PluginHost Host, PluginManager Manager, InMemoryConfigService Config) Host(params IBuiltInPlugin[] builtIns)
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, builtInPlugins: builtIns, agentVersion: "2.0.0");
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance,
            new FakeProcessLauncher(), dataRoot: Path.Combine(_root, "data"), tuneOptions: o => FastOptions(o.RestartPolicy));
        return (host, manager, config);
    }

    [Fact]
    public async Task Host_StartsEnabledServices_SkipsDisabledOnes_AndStopsAllOnShutdown()
    {
        var enabled = new FakeBuiltInPlugin("svc.on");
        var disabled = new FakeBuiltInPlugin("svc.off", enabledByDefault: false);
        var (host, _, _) = Host(enabled, disabled);

        await host.ReconcileAsync();
        await WaitUntilAsync(() => enabled.Factory.Last?.Started == true);
        Assert.Empty(disabled.Factory.Created);

        var statuses = host.GetStatuses().ToDictionary(s => s.PluginId);
        Assert.Equal(PluginRunState.Running, statuses["svc.on"].State);
        Assert.Equal(PluginRunState.Disabled, statuses["svc.off"].State);
        Assert.True(statuses["svc.on"].IsBuiltIn);
        Assert.Equal(new[] { "network.loopback" }, statuses["svc.on"].Capabilities);

        await host.StopAllAsync();
        Assert.True(enabled.Factory.Last!.Cancelled);
        Assert.Equal(PluginRunState.Stopped, host.GetStatus("svc.on")!.State);
    }

    [Fact]
    public async Task Host_ConfigurationChange_RestartsWithTheNewValues_DisableStops()
    {
        var plugin = new FakeBuiltInPlugin("svc");
        var (host, manager, _) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true);
        Assert.Equal(5, plugin.Contexts.Last().GetInt("interval", 0));

        Assert.True((await manager.ConfigureAsync("svc", null, new JsonObject { ["interval"] = 9 })).Success);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Created.Count == 2 && plugin.Factory.Last!.Started);
        Assert.True(plugin.Factory.Created.First().Cancelled);
        Assert.Equal(9, plugin.Contexts.Last().GetInt("interval", 0));

        Assert.True((await manager.ConfigureAsync("svc", false, null)).Success);
        await host.ReconcileAsync();
        Assert.True(plugin.Factory.Last!.Cancelled);
        Assert.Equal(PluginRunState.Disabled, host.GetStatus("svc")!.State);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task Host_DisableThenEnable_StartsThePluginAgain()
    {
        // Review plugins-01: a plugin stopped because it was disabled stayed Stopped after it was enabled again.
        var plugin = new FakeBuiltInPlugin("svc");
        var (host, manager, _) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true);

        Assert.True((await manager.ConfigureAsync("svc", false, null)).Success);
        await host.ReconcileAsync();
        Assert.True(plugin.Factory.Last!.Cancelled);
        Assert.Equal(PluginRunState.Disabled, host.GetStatus("svc")!.State);

        Assert.True((await manager.ConfigureAsync("svc", true, null)).Success);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Created.Count == 2 && plugin.Factory.Last!.Started, because: "enabled again");
        Assert.Equal(PluginRunState.Running, host.GetStatus("svc")!.State);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task Host_CapabilityRevokedThenAllowedAgain_StartsThePluginAgain_ButAnOperatorStopSticks()
    {
        var plugin = new FakeBuiltInPlugin("svc", capabilities: new List<string> { "plc.read" });
        var (host, _, config) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true);

        config.Config.AllowedPluginCapabilities.Remove("plc.read");
        await host.ReconcileAsync();
        Assert.Equal(PluginRunState.Failed, host.GetStatus("svc")!.State);
        config.Config.AllowedPluginCapabilities.Add("plc.read");
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Created.Count == 2 && plugin.Factory.Last!.Started, because: "allowed again");

        // Stopped by an operator, then blocked and unblocked: it stays stopped until started.
        Assert.True((await host.StopAsync("svc")).Success);
        config.Config.AllowedPluginCapabilities.Remove("plc.read");
        await host.ReconcileAsync();
        config.Config.AllowedPluginCapabilities.Add("plc.read");
        await host.ReconcileAsync();
        await Task.Delay(100);
        Assert.Equal(2, plugin.Factory.Created.Count);
        Assert.Equal(PluginRunState.Stopped, host.GetStatus("svc")!.State);
    }

    [Fact]
    public async Task Host_AFailedStart_IsTriedAgain_WhenTheConfigurationChanges()
    {
        var plugin = new FakeBuiltInPlugin("svc");
        plugin.Factory.Configure = _ => throw new InvalidOperationException("baseUrl is required");
        var (host, manager, _) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => host.GetStatus("svc")!.State == PluginRunState.Failed);

        plugin.Factory.Configure = null;
        Assert.True((await manager.ConfigureAsync("svc", null, new JsonObject { ["interval"] = 7 })).Success);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true, because: "the changed configuration is started");
        Assert.Equal(7, plugin.Contexts.Last().GetInt("interval", 0));
        await host.StopAllAsync();
    }

    [Fact]
    public async Task Host_OperatorStop_SurvivesReconcile_UntilStartedAgain()
    {
        var plugin = new FakeBuiltInPlugin("svc");
        var (host, _, _) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true);

        var stop = await host.StopAsync("svc");
        Assert.True(stop.Success);
        await host.ReconcileAsync();
        await Task.Delay(50);
        Assert.Single(plugin.Factory.Created);
        Assert.Equal(PluginRunState.Stopped, host.GetStatus("svc")!.State);

        var start = await host.StartAsync("svc");
        Assert.True(start.Success, start.Message);
        await WaitUntilAsync(() => plugin.Factory.Created.Count == 2 && plugin.Factory.Last!.Started);

        var restart = await host.RestartAsync("svc");
        Assert.True(restart.Success);
        await WaitUntilAsync(() => plugin.Factory.Created.Count == 3 && plugin.Factory.Last!.Started);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task Host_RefusesToStartPluginsWhoseCapabilitiesThePolicyNoLongerAllows()
    {
        var plugin = new FakeBuiltInPlugin("svc", capabilities: new List<string> { "plc.read" });
        var (host, _, config) = Host(plugin);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true);

        config.Config.AllowedPluginCapabilities.Remove("plc.read");
        await host.ReconcileAsync();
        Assert.True(plugin.Factory.Last!.Cancelled);
        var status = host.GetStatus("svc")!;
        Assert.Equal(PluginRunState.Failed, status.State);
        Assert.Contains("plc.read", status.Detail);

        var start = await host.StartAsync("svc");
        Assert.False(start.Success);
        Assert.Equal(ErrorCode.PluginExecutionDenied, start.ErrorCode);
    }

    [Fact]
    public async Task Host_InstalledServiceBundle_RunsAsAProcess_WithScrubbedEnvironment_AndUninstallStopsIt()
    {
        var (_, manager, config) = Host();
        var launcher = new FakeProcessLauncher();
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance,
            launcher, dataRoot: Path.Combine(_root, "data"), tuneOptions: o => FastOptions(o.RestartPolicy));

        var manifest = new PluginManifest
        {
            PluginId = "collector",
            Version = "1.0.0",
            Entrypoint = "run.sh",
            ManifestSchemaVersion = 2,
            Kind = PluginKinds.Service,
            Capabilities = new() { "network" },
            ConfigurationSchema = new PluginConfigurationSchema { Properties = new(StringComparer.OrdinalIgnoreCase) { ["target"] = new PluginConfigurationProperty { Type = "string" } } }
        };
        var bundle = TestPluginSigning.Sign(new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "sleep 1000" } });
        Assert.True((await manager.InstallPluginAsync(bundle)).Success);
        Assert.True((await manager.ConfigureAsync("collector", null, new JsonObject { ["target"] = "10.0.0.5" })).Success);

        Environment.SetEnvironmentVariable("HEIMDALL_TERMINAL_TOKEN", "must-not-leak");
        try
        {
            await host.ReconcileAsync();
            await WaitUntilAsync(() => launcher.Last != null);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HEIMDALL_TERMINAL_TOKEN", null);
        }

        var process = launcher.Last!;
        var env = process.StartInfo.Environment;
        Assert.Equal("collector", env["HEIMDALL_PLUGIN_ID"]);
        Assert.Equal("network", env["HEIMDALL_PLUGIN_CAPABILITIES"]);
        Assert.False(env.ContainsKey("HEIMDALL_TERMINAL_TOKEN"));
        Assert.False(env.ContainsKey("HEIMDALL_EXTENSION_KEY")); // no localapi capability
        string configFile = env["HEIMDALL_PLUGIN_CONFIG_FILE"]!;
        Assert.Contains("10.0.0.5", File.ReadAllText(configFile));
        Assert.Equal("/bin/bash", process.StartInfo.FileName);
        Assert.Equal(PluginRunState.Running, host.GetStatus("collector")!.State);

        // A crash of the process is restarted.
        process.Exit(2);
        await WaitUntilAsync(() => launcher.Started.Count == 2);
        Assert.Equal(2, host.GetStatus("collector")!.LastExitCode);

        Assert.True(await manager.UninstallPluginAsync("collector"));
        await host.ReconcileAsync();
        Assert.True(launcher.Last!.Killed);
        Assert.Null(host.GetStatus("collector"));
    }

    [Fact]
    public async Task AProcessPluginsConfiguration_AndTheStoredBundles_AreReadableByTheServiceAccountOnly()
    {
        // Review docs-08: both were written with AtomicFile's owner-only mode, which Windows ignores, so there they inherited
        // %ProgramData%'s "Users: read" (the plugin's secret values in clear text). RestrictedFile sets an ACL there.
        var (_, manager, config) = Host();
        var launcher = new FakeProcessLauncher();
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance,
            launcher, dataRoot: Path.Combine(_root, "data"), tuneOptions: o => FastOptions(o.RestartPolicy));
        var manifest = new PluginManifest
        {
            PluginId = "collector",
            Version = "1.0.0",
            Entrypoint = "run.sh",
            ManifestSchemaVersion = 2,
            Kind = PluginKinds.Service,
            ConfigurationSchema = new PluginConfigurationSchema { Properties = new(StringComparer.OrdinalIgnoreCase) { ["apiToken"] = new PluginConfigurationProperty { Type = "string", Secret = true } } }
        };
        var bundle = TestPluginSigning.Sign(new PluginPackageBundle { Manifest = manifest, Files = new Dictionary<string, string> { ["run.sh"] = "sleep 1000" } });
        Assert.True((await manager.InstallPluginAsync(bundle)).Success);
        Assert.True((await manager.ConfigureAsync("collector", null, new JsonObject { ["apiToken"] = "s3cret" })).Success);
        await host.ReconcileAsync();
        await WaitUntilAsync(() => launcher.Last != null);
        string configFile = launcher.Last!.StartInfo.Environment["HEIMDALL_PLUGIN_CONFIG_FILE"]!;
        Assert.Contains("s3cret", File.ReadAllText(configFile));
        await host.StopAllAsync();

        string storeDir = Path.Combine(_root, "store");
        new FilePluginStore(storeDir).Save(new StoredPlugin("collector", bundle, bundle with { Manifest = manifest with { Version = "0.9.0" } }, DateTimeOffset.UtcNow));
        var storedFiles = Directory.GetFiles(Path.Combine(storeDir, "collector"), "*.json", SearchOption.AllDirectories);
        Assert.Equal(3, storedFiles.Length);   // plugin.json and both versions

        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(ownerOnly, File.GetUnixFileMode(configFile));
            foreach (var file in storedFiles) Assert.Equal(ownerOnly, File.GetUnixFileMode(file));
            // A file an older agent left readable is restricted when the store is loaded.
            string versionFile = Path.Combine(storeDir, "collector", "versions", "1.0.0.json");
            File.SetUnixFileMode(versionFile, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
            Assert.Single(new FilePluginStore(storeDir).LoadAll());
            Assert.Equal(ownerOnly, File.GetUnixFileMode(versionFile));
        }

        // The Windows half (RestrictedFile's ACL) cannot run here: the files must at least not go through AtomicFile.Write,
        // whose owner-only mode Windows ignores.
        foreach (var source in new[] { "ProcessPluginRuntime.cs", "PluginStore.cs" })
            Assert.DoesNotContain("AtomicFile.Write(", File.ReadAllText(Path.Combine(RepoRoot(), "src", "agent", "Heimdall.Agent.Daemon", "Infrastructure", "Plugins", source)));
    }

    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Heimdall.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repository root not found");
    }

    [Fact]
    public async Task ABuiltInPlugin_RejectsAConfigurationItWouldRefuse_BeforeItIsSaved()
    {
        // Coordinator request with C6: a PLUGIN_CONTROL configure the kiosk would refuse at its start was saved first.
        var picky = new PickyBuiltIn();
        var (_, manager, config) = Host(picky);

        var refused = await manager.ConfigureAsync("picky", null, new JsonObject { ["url"] = "http://intranet/hmi" });
        Assert.False(refused.Success);
        Assert.Equal(ErrorCode.InvalidInput, refused.ErrorCode);
        Assert.Contains("url must use https", refused.Message);
        Assert.Null(config.Config.Plugins?.GetValueOrDefault("picky")?.Configuration);

        // The plugin sees the effective configuration (defaults applied) and failures of its own check are a refusal.
        Assert.True((await manager.ConfigureAsync("picky", null, new JsonObject { ["url"] = "https://intranet/hmi" })).Success);
        Assert.Equal(7, (int)picky.Checked.Last()["zoom"]!);
        var crashed = await manager.ConfigureAsync("picky", null, new JsonObject { ["url"] = "https://throw" });
        Assert.False(crashed.Success);
        Assert.Contains("could not check it", crashed.Message);

        // Enabling or disabling alone is never refused by the plugin's check.
        Assert.True((await manager.ConfigureAsync("picky", false, null)).Success);
        Assert.Equal("https://intranet/hmi", (string)config.Config.Plugins!["picky"].Configuration!["url"]!);
    }

    private sealed class PickyBuiltIn : IBuiltInPlugin
    {
        public PluginManifest Manifest { get; } = new FakeBuiltInPlugin("picky", schema: new PluginConfigurationSchema
        {
            Properties = new(StringComparer.OrdinalIgnoreCase)
            {
                ["url"] = new PluginConfigurationProperty { Type = "string" },
                ["zoom"] = new PluginConfigurationProperty { Type = "integer", Default = System.Text.Json.JsonSerializer.SerializeToElement(7) }
            }
        }).Manifest;

        public List<JsonObject> Checked { get; } = new();

        public IPluginRuntime CreateRuntime(PluginContext context) => new FakeRuntimeFactory().Create();

        public IReadOnlyList<string> ValidateConfiguration(JsonObject configuration)
        {
            Checked.Add(configuration);
            string url = (string?)configuration["url"] ?? "";
            if (url == "https://throw") throw new InvalidOperationException("boom");
            return url.StartsWith("https://", StringComparison.Ordinal) ? Array.Empty<string>() : new[] { "url must use https." };
        }
    }

    [Fact]
    public async Task ACommandPluginsStatus_ReportsTheConfinementOfItsExecutions()
    {
        // Review ui-11: only supervised service plugins reported a confinement, so the dashboard showed command plugins
        // (the default kind) as "not a separate process".
        var builtIn = new FakeBuiltInPlugin("svc.on");
        var (host, manager, _) = Host(builtIn);
        var manifest = new PluginManifest
        {
            PluginId = "probe-cmd",
            Version = "1.0.0",
            Entrypoint = "run.sh",
            ManifestSchemaVersion = 2,
            Capabilities = new List<string> { "plc.read" },
            Confinement = new PluginConfinementOptions { Level = "strict" }
        };
        var installed = await manager.InstallPluginAsync(TestPluginSigning.Sign(new PluginPackageBundle { Manifest = manifest, Files = new() { ["run.sh"] = "echo ok" } }));
        Assert.True(installed.Success, installed.Message);

        var status = host.GetStatus("probe-cmd")!;
        Assert.Equal(PluginKinds.Command, status.Kind);
        var confinement = status.Extra!["confinement"]!.AsObject();
        Assert.Equal("strict", (string)confinement["level"]!);
        Assert.NotNull(confinement["mechanism"]);
        Assert.NotNull(confinement["applied"]);
        Assert.Contains(host.GetStatuses(), s => s.PluginId == "probe-cmd" && s.Extra?["confinement"] != null);

        // A built-in plugin runs inside the agent: it gets no planned process confinement.
        await host.ReconcileAsync();
        await WaitUntilAsync(() => host.GetStatus("svc.on")!.State == PluginRunState.Running);
        Assert.Null(host.GetStatus("svc.on")!.Extra?["confinement"]);
        await host.StopAllAsync();
    }

    [Fact]
    public async Task PluginControlCommand_DrivesTheHost()
    {
        var plugin = new FakeBuiltInPlugin("svc");
        var (host, manager, config) = Host(plugin);
        var handler = new CommandHandler(config, NullLogger<CommandHandler>.Instance, manager,
            authenticator: new AcceptAll(), pluginHost: host);

        async Task<CommandExecutionResult> Send(object payload) => await handler.HandleCommandAsync(new Heimdall.Shared.Protos.ServerCommand
        {
            Type = "PLUGIN_CONTROL",
            Payload = System.Text.Json.JsonSerializer.Serialize(payload)
        });

        var start = await Send(new { pluginId = "svc", operation = "start" });
        Assert.True(start.Success, start.Message);
        await WaitUntilAsync(() => plugin.Factory.Last?.Started == true);
        Assert.Matches("\"state\":\"(Starting|Running)\"", start.Message);

        var configure = await Send(new { pluginId = "svc", operation = "configure", configuration = new { password = "s3cr3t" } });
        Assert.True(configure.Success, configure.Message);
        Assert.DoesNotContain("s3cr3t", configure.Message);

        var stop = await Send(new { pluginId = "svc", operation = "stop" });
        Assert.True(stop.Success);
        Assert.Contains("\"state\":\"Stopped\"", stop.Message);

        Assert.False((await Send(new { pluginId = "svc", operation = "explode" })).Success);
        Assert.Equal(ErrorCode.PluginNotFound, (await Send(new { pluginId = "nope", operation = "start" })).ErrorCode);
        Assert.False((await Send(new { pluginId = "svc", operation = "rollback" })).Success);
        await host.StopAllAsync();
    }

    private sealed class AcceptAll : ICommandAuthenticator
    {
        public CommandAuthentication Authenticate(Heimdall.Shared.Protos.ServerCommand command) => CommandAuthentication.Accept("test");
    }
}
