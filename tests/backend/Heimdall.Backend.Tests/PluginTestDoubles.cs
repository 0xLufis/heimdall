using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Plugins;
using Heimdall.Shared.Protos;
using Microsoft.Extensions.Logging;

namespace Heimdall.Backend.Tests;

/// <summary>Test doubles for the plugin lifecycle and kiosk browser tests.</summary>
internal static class PluginTestDoubles
{
    public static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000, string? because = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("Condition not met in time" + (because != null ? ": " + because : "."));
            await Task.Delay(10);
        }
    }

    public static PluginSupervisorOptions FastOptions(string policy = PluginRestartPolicies.Always) => new()
    {
        BackoffBase = TimeSpan.FromMilliseconds(20),
        BackoffMax = TimeSpan.FromMilliseconds(80),
        StableAfter = TimeSpan.FromSeconds(30),
        HealthCheckInterval = TimeSpan.FromMilliseconds(20),
        HealthCheckTimeout = TimeSpan.FromSeconds(1),
        UnhealthyThreshold = 3,
        StopTimeout = TimeSpan.FromSeconds(5),
        RestartPolicy = policy
    };
}

/// <summary>In-memory configuration service (no agent.json on disk).</summary>
internal static class TestPlugins
{
    /// <summary>
    /// A sandbox service for tests that really start plugin processes on the build machine, which cannot apply OS
    /// confinement (no root, no systemd service manager access): the agent policy that allows unconfined plugins is
    /// switched on, as an operator would on such a host. Confinement itself is tested in PluginConfinementTests.
    /// </summary>
    public static PluginSandboxService UnconfinedSandbox(IConfigurationService config)
    {
        config.Config.AllowUnconfinedPlugins = true;
        return new PluginSandboxService(config, Microsoft.Extensions.Logging.Abstractions.NullLogger<PluginSandboxService>.Instance);
    }
}

internal sealed class InMemoryConfigService : IConfigurationService
{
    public InMemoryConfigService(AgentConfig? config = null) => Config = config ?? new AgentConfig { Environment = "Development" };
    public AgentConfig Config { get; }
    public int Saves { get; private set; }
    public bool VerifyServerSignature(byte[] data, string? signatureBase64) => false;
    public bool UpdateConfigSigned(string payload, string? signature) => false;
    public bool ApplyAuthenticatedConfigUpdate(string payload) => false;
    public void SaveConfig(AgentConfig config) => Saves++;
}

internal sealed class FakeProcess : IPluginProcess
{
    private readonly TaskCompletionSource<int> _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static int _nextId = 1000;

    public FakeProcess(ProcessStartInfo startInfo) => StartInfo = startInfo;

    public ProcessStartInfo StartInfo { get; }
    public int Id { get; } = Interlocked.Increment(ref _nextId);
    public bool HasExited => _exit.Task.IsCompleted;
    public int? ExitCode => HasExited ? _exit.Task.Result : null;
    public bool Killed { get; private set; }

    public Action? OnExit { get; set; }

    public void Exit(int code)
    {
        if (_exit.TrySetResult(code)) OnExit?.Invoke();
    }
    public Task WaitForExitAsync(CancellationToken cancellationToken) => _exit.Task.WaitAsync(cancellationToken);

    public void Kill()
    {
        Killed = true;
        if (_exit.TrySetResult(-9)) OnExit?.Invoke();
    }

    public void Dispose() { }
}

internal sealed class FakeProcessLauncher : IPluginProcessLauncher
{
    public ConcurrentQueue<FakeProcess> Started { get; } = new();
    public Action<FakeProcess>? OnStart { get; set; }

    public IPluginProcess Start(ProcessStartInfo startInfo, ILogger? outputLogger = null)
    {
        var process = new FakeProcess(startInfo);
        Started.Enqueue(process);
        OnStart?.Invoke(process);
        return process;
    }

    public FakeProcess? Last => Started.LastOrDefault();

    /// <summary>Processes started through <see cref="IPluginProcessLauncher.StartAsLocalService"/>.</summary>
    public ConcurrentQueue<FakeProcess> StartedAsLocalService { get; } = new();

    public IPluginProcess StartAsLocalService(ProcessStartInfo startInfo)
    {
        var process = (FakeProcess)Start(startInfo);
        StartedAsLocalService.Enqueue(process);
        return process;
    }
}

/// <summary>Runtime whose behaviour the test controls.</summary>
internal sealed class FakeRuntime : IPluginRuntime
{
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _crash;

    public int Number { get; init; }
    public bool Started { get; private set; }
    public bool Cancelled { get; private set; }
    public PluginHealth Health { get; set; } = PluginHealth.Healthy;

    public void Crash(Exception ex) { _crash = ex; _exit.TrySetResult(); }
    public void ExitCleanly() => _exit.TrySetResult();

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        Started = true;
        try
        {
            await _exit.Task.WaitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            Cancelled = true;
            throw;
        }
        if (_crash != null) throw _crash;
    }

    public Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken) => Task.FromResult(Health);
}

/// <summary>Factory handing out <see cref="FakeRuntime"/>s and remembering them.</summary>
internal sealed class FakeRuntimeFactory
{
    private int _count;
    public ConcurrentQueue<FakeRuntime> Created { get; } = new();
    public Action<FakeRuntime>? Configure { get; set; }
    public FakeRuntime? Last => Created.LastOrDefault();

    public IPluginRuntime Create()
    {
        var runtime = new FakeRuntime { Number = Interlocked.Increment(ref _count) };
        Configure?.Invoke(runtime);
        Created.Enqueue(runtime);
        return runtime;
    }
}

/// <summary>A built-in service plugin backed by <see cref="FakeRuntimeFactory"/>.</summary>
internal sealed class FakeBuiltInPlugin : IBuiltInPlugin
{
    public FakeBuiltInPlugin(string id = "test.service", bool enabledByDefault = true, List<string>? capabilities = null, PluginConfigurationSchema? schema = null)
    {
        Manifest = new PluginManifest
        {
            PluginId = id,
            Name = "Test service",
            Version = "1.0.0",
            Entrypoint = "builtin:test",
            ManifestSchemaVersion = 2,
            Kind = PluginKinds.Service,
            Capabilities = capabilities ?? new List<string> { "network.loopback" },
            Service = new PluginServiceOptions { RestartPolicy = PluginRestartPolicies.Always },
            ConfigurationSchema = schema ?? new PluginConfigurationSchema
            {
                Properties = new(StringComparer.OrdinalIgnoreCase)
                {
                    ["interval"] = new PluginConfigurationProperty { Type = "integer", Default = System.Text.Json.JsonSerializer.SerializeToElement(5), Minimum = 1 },
                    ["password"] = new PluginConfigurationProperty { Type = "string", Secret = true }
                }
            }
        };
        EnabledByDefault = enabledByDefault;
    }

    public PluginManifest Manifest { get; }
    public bool EnabledByDefault { get; }
    public FakeRuntimeFactory Factory { get; } = new();
    public List<PluginContext> Contexts { get; } = new();

    public IPluginRuntime CreateRuntime(PluginContext context)
    {
        Contexts.Add(context);
        return Factory.Create();
    }
}

internal sealed class FakeCdpClient : ICdpClient
{
    public volatile bool Reachable;
    public bool HasPage = true;
    /// <summary>The pages /json/list shows (null: one about:blank page, id "1"); replace the list to change them.</summary>
    public volatile IReadOnlyList<CdpTarget>? Pages;
    public int TargetListings;
    public ConcurrentQueue<string> Navigations { get; } = new();
    /// <summary>Navigations of one given target (NavigateTargetAsync): target id and URL.</summary>
    public ConcurrentQueue<(string TargetId, string Url)> TargetNavigations { get; } = new();
    public int Reloads;
    public int Closes;
    public Action? OnClose { get; set; }
    /// <summary>Browser.close never returns and ignores its cancellation token (a peer that never answers).</summary>
    public bool CloseHangs { get; set; }

    /// <summary>The browser id the endpoint reports (<c>/devtools/browser/&lt;id&gt;</c>).</summary>
    public string BrowserId { get; set; } = "x";

    public Task<CdpVersion?> GetVersionAsync(int port, CancellationToken cancellationToken) =>
        Task.FromResult(Reachable ? new CdpVersion("HeadlessChrome/131.0.0.0", "1.3", "UA", $"ws://127.0.0.1:{port}/devtools/browser/{BrowserId}") : null);

    public Task<IReadOnlyList<CdpTarget>> GetTargetsAsync(int port, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref TargetListings);
        return Task.FromResult<IReadOnlyList<CdpTarget>>(Reachable && HasPage
            ? Pages ?? new[] { new CdpTarget("1", "page", "about:blank", "", $"ws://127.0.0.1:{port}/devtools/page/1") }
            : Array.Empty<CdpTarget>());
    }

    public Task NavigateTargetAsync(CdpTarget target, int port, string url, CancellationToken cancellationToken)
    {
        TargetNavigations.Enqueue((target.Id, url));
        Navigations.Enqueue(url);
        return Task.CompletedTask;
    }

    public Task NavigateAsync(int port, string url, CancellationToken cancellationToken, string? pageOrigin = null)
    {
        Navigations.Enqueue(url);
        return Task.CompletedTask;
    }

    public Task ReloadAsync(int port, bool ignoreCache, CancellationToken cancellationToken, string? pageOrigin = null)
    {
        Interlocked.Increment(ref Reloads);
        return Task.CompletedTask;
    }

    public Task<byte[]> CaptureScreenshotAsync(int port, CancellationToken cancellationToken, string? pageOrigin = null) => Task.FromResult(new byte[] { 0x89, 0x50, 0x4E, 0x47 });

    public Task<bool> CloseBrowserAsync(int port, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref Closes);
        if (CloseHangs) return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        OnClose?.Invoke();
        return Task.FromResult(true);
    }
}

internal sealed class FakeSessionProbe : IInteractiveSessionProbe
{
    public bool CanShowWindows { get; set; }
    public bool RunningAsRoot { get; set; }
    public bool RunningAsLocalSystem { get; set; }
}

/// <summary>Collects every formatted log message (to prove secrets are never logged).</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Messages { get; } = new();
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this);
    public void Dispose() { }

    private sealed class CapturingLogger : ILogger
    {
        private readonly CapturingLoggerProvider _provider;
        public CapturingLogger(CapturingLoggerProvider provider) => _provider = provider;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _provider.Messages.Enqueue(formatter(state, exception) + (exception != null ? " " + exception.Message : string.Empty));
    }
}
