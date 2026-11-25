namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging;

/// <summary>Supervision settings of one service plugin.</summary>
public sealed record PluginSupervisorOptions
{
    /// <summary>Delay before the first restart; doubles per consecutive failure up to <see cref="BackoffMax"/>.</summary>
    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan BackoffMax { get; init; } = TimeSpan.FromMinutes(5);
    /// <summary>A run that lasted this long resets the consecutive-failure count (it was not a crash loop).</summary>
    public TimeSpan StableAfter { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan HealthCheckInterval { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan HealthCheckTimeout { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Consecutive failed health checks after which the instance counts as hung and is restarted.</summary>
    public int UnhealthyThreshold { get; init; } = 3;
    /// <summary>How long a stop waits for the instance to end before it kills it.</summary>
    public TimeSpan StopTimeout { get; init; } = TimeSpan.FromSeconds(15);
    /// <summary>How long a stop waits, after it killed an instance that outlived <see cref="StopTimeout"/>, for it to end.</summary>
    public TimeSpan KillTimeout { get; init; } = TimeSpan.FromSeconds(5);
    /// <summary>Consecutive failures after which the plugin is given up (<see cref="PluginRunState.Failed"/>); 0 = never.</summary>
    public int MaxConsecutiveFailures { get; init; }
    public string RestartPolicy { get; init; } = PluginRestartPolicies.OnFailure;

    /// <summary>Restart delay after the <paramref name="consecutiveFailures"/>-th failure in a row (1-based).</summary>
    public TimeSpan BackoffFor(int consecutiveFailures)
    {
        if (consecutiveFailures < 1) consecutiveFailures = 1;
        double factor = Math.Pow(2, Math.Min(consecutiveFailures - 1, 30));
        double ms = Math.Min(BackoffBase.TotalMilliseconds * factor, BackoffMax.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ms);
    }
}

/// <summary>Raised by a runtime whose process ended with a non-zero exit code.</summary>
public sealed class PluginExitedException : Exception
{
    public PluginExitedException(int exitCode, string? detail = null)
        : base(detail ?? $"Exited with code {exitCode}.") => ExitCode = exitCode;

    public int ExitCode { get; }
}

/// <summary>Point-in-time state of a supervised plugin.</summary>
public sealed record SupervisedPluginSnapshot(
    PluginRunState State,
    PluginHealthState Health,
    string? HealthDetail,
    string? Detail,
    int Restarts,
    int ConsecutiveFailures,
    int? LastExitCode,
    string? LastError,
    DateTimeOffset? StartedUtc,
    DateTimeOffset? NextRestartUtc,
    JsonObject? Extra);

/// <summary>
/// Runs one service plugin and keeps it running: restarts it after an exit or crash with exponential
/// back-off (reset after a stable run), restarts it when its health check fails repeatedly (hang), gives
/// up after <see cref="PluginSupervisorOptions.MaxConsecutiveFailures"/>, and stops it on request.
/// A failure to create the runtime (invalid configuration, missing capability) is final: it is reported
/// as <see cref="PluginRunState.Failed"/> and not retried until the plugin is started again.
/// </summary>
public sealed class SupervisedPlugin : IAsyncDisposable
{
    private readonly Func<IPluginRuntime> _runtimeFactory;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly object _gate = new();

    private CancellationTokenSource? _supervisorCts;
    private Task? _loop;
    private IPluginRuntime? _runtime;

    private PluginRunState _state = PluginRunState.Stopped;
    private PluginHealthState _health = PluginHealthState.Unknown;
    private string? _healthDetail;
    private string? _detail;
    private int _restarts;
    private int _consecutiveFailures;
    private int? _lastExitCode;
    private string? _lastError;
    private DateTimeOffset? _startedUtc;
    private DateTimeOffset? _nextRestartUtc;

    public SupervisedPlugin(string pluginId, Func<IPluginRuntime> runtimeFactory, PluginSupervisorOptions options, ILogger logger, TimeProvider? time = null)
    {
        PluginId = pluginId;
        _runtimeFactory = runtimeFactory;
        Options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public string PluginId { get; }
    public PluginSupervisorOptions Options { get; }

    /// <summary>The instance currently running (null between runs).</summary>
    public IPluginRuntime? CurrentRuntime { get { lock (_gate) return _runtime; } }

    public bool IsActive { get { lock (_gate) return _loop is { IsCompleted: false }; } }

    public SupervisedPluginSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                var state = _state;
                string? detail = _detail;
                JsonObject? extra = null;
                if (_runtime != null)
                {
                    try { extra = _runtime.DescribeStatus(); } catch (Exception) { /* status must not fail */ }
                    if (state == PluginRunState.Running && _runtime.DelegatedTo is { } delegatedTo)
                    {
                        state = PluginRunState.Delegated;
                        detail = delegatedTo;
                    }
                }
                return new SupervisedPluginSnapshot(state, _health, _healthDetail, detail, _restarts, _consecutiveFailures,
                    _lastExitCode, _lastError, _startedUtc, _nextRestartUtc, extra);
            }
        }
    }

    /// <summary>Starts supervision (no-op while already supervising). Clears a previous crash-loop failure.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is { IsCompleted: false }) return;
            _supervisorCts?.Dispose();
            _supervisorCts = new CancellationTokenSource();
            _consecutiveFailures = 0;
            _detail = null;
            _nextRestartUtc = null;
            _state = PluginRunState.Starting;
            var token = _supervisorCts.Token;
            _loop = Task.Run(() => SuperviseAsync(token));
        }
    }

    /// <summary>
    /// Stops the instance and the supervision: cancels the run and waits up to
    /// <see cref="PluginSupervisorOptions.StopTimeout"/>; a run that has not ended by then is killed
    /// (<see cref="IPluginRuntime.Kill"/>) and given <see cref="PluginSupervisorOptions.KillTimeout"/> more. The plugin is
    /// <see cref="PluginRunState.Stopped"/> only once its supervision has ended; one that outlives the kill stays
    /// <see cref="PluginRunState.Stopping"/> and <see cref="IsActive"/>, so nothing starts a second instance next to it
    /// (review main-24: it used to be reported Stopped while it kept running, and was then started again beside itself).
    /// </summary>
    public async Task StopAsync(string? reason = null)
    {
        Task? loop;
        CancellationTokenSource? supervision;
        lock (_gate)
        {
            loop = _loop;
            if (loop == null || loop.IsCompleted)
            {
                if (_state is not PluginRunState.Failed) _state = PluginRunState.Stopped;
                if (reason != null) _detail = reason;
                return;
            }
            _state = PluginRunState.Stopping;
            supervision = _supervisorCts;
        }
        if (supervision != null) await supervision.CancelAsync().ConfigureAwait(false);

        if (!await EndsWithinAsync(loop, Options.StopTimeout).ConfigureAwait(false))
        {
            IPluginRuntime? runtime;
            lock (_gate) runtime = _runtime;
            _logger.LogWarning("Plugin '{PluginId}' did not stop within {Timeout}s; killing it.", PluginId, Options.StopTimeout.TotalSeconds);
            try
            {
                runtime?.Kill();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Killing plugin '{PluginId}' failed.", PluginId);
            }
            if (!await EndsWithinAsync(loop, Options.KillTimeout).ConfigureAwait(false))
            {
                _logger.LogError("Plugin '{PluginId}' still runs after it was killed; it stays Stopping and is not started again before it has ended.", PluginId);
                lock (_gate) _detail = "Did not end when it was stopped and killed; still stopping.";
                return;
            }
        }

        lock (_gate)
        {
            _state = PluginRunState.Stopped;
            _detail = reason;
            _nextRestartUtc = null;
        }
    }

    /// <summary>Whether the supervision loop ended within <paramref name="timeout"/>, however it ended.</summary>
    private async Task<bool> EndsWithinAsync(Task loop, TimeSpan timeout)
    {
        try
        {
            await loop.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            // cancelled: ended
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Plugin '{PluginId}' supervision ended with an error while stopping.", PluginId);
        }
        return true;
    }

    /// <summary>Stops and starts the plugin; false (and nothing started) when the old instance did not end.</summary>
    public async Task<bool> RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        if (IsActive) return false;
        lock (_gate) _restarts++;
        Start();
        return true;
    }

    /// <summary>Marks the plugin failed without running it (e.g. capability denied, incompatible).</summary>
    public void MarkFailed(string reason)
    {
        lock (_gate)
        {
            _state = PluginRunState.Failed;
            _detail = reason;
        }
    }

    /// <summary>
    /// Runs <see cref="SuperviseCoreAsync"/>; anything it did not expect ends the supervision as <see cref="PluginRunState.Failed"/>
    /// with the reason, never as a faulted loop behind a status that still says Running (review plugins-13).
    /// </summary>
    private async Task SuperviseAsync(CancellationToken supervisorToken)
    {
        try
        {
            await SuperviseCoreAsync(supervisorToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !supervisorToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Supervision of plugin '{PluginId}' failed; it is not restarted until it is started again.", PluginId);
            lock (_gate)
            {
                _state = PluginRunState.Failed;
                _detail = "Supervision failed: " + ex.Message;
                _lastError = ex.Message;
                _runtime = null;
                _nextRestartUtc = null;
            }
        }
    }

    private async Task SuperviseCoreAsync(CancellationToken supervisorToken)
    {
        while (!supervisorToken.IsCancellationRequested)
        {
            IPluginRuntime runtime;
            try
            {
                runtime = _runtimeFactory();
            }
            catch (Exception ex)
            {
                _logger.LogError("Plugin '{PluginId}' cannot be started: {Reason}", PluginId, ex.Message);
                lock (_gate)
                {
                    _state = PluginRunState.Failed;
                    _detail = ex.Message;
                    _lastError = ex.Message;
                }
                return;
            }

            DateTimeOffset startedAt = _time.GetUtcNow();
            lock (_gate)
            {
                _runtime = runtime;
                _state = PluginRunState.Running;
                _startedUtc = startedAt;
                _nextRestartUtc = null;
                _health = PluginHealthState.Unknown;
                _healthDetail = null;
                _detail = null;
            }

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(supervisorToken);
            var hung = new StrongBox();
            var healthTask = MonitorHealthAsync(runtime, runCts, hung);

            Exception? error = null;
            int? exitCode = null;
            try
            {
                await Task.Run(() => runtime.RunAsync(runCts.Token), CancellationToken.None).ConfigureAwait(false);
                exitCode = 0;
            }
            catch (OperationCanceledException) when (runCts.IsCancellationRequested)
            {
                // stopped (or killed as hung)
            }
            catch (PluginExitedException ex)
            {
                exitCode = ex.ExitCode;
                error = ex;
            }
            catch (Exception ex)
            {
                error = ex;
            }

            await runCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await healthTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // ended with the run
            }
            catch (Exception ex)
            {
                // The health check is the supervisor's helper: its failure must not end the supervision.
                _logger.LogWarning(ex, "Health monitoring of plugin '{PluginId}' failed.", PluginId);
            }
            if (runtime is IAsyncDisposable asyncDisposable)
            {
                try { await asyncDisposable.DisposeAsync().ConfigureAwait(false); } catch (Exception ex) { _logger.LogDebug(ex, "Disposing plugin '{PluginId}' runtime failed.", PluginId); }
            }
            else if (runtime is IDisposable disposable)
            {
                try { disposable.Dispose(); } catch (Exception ex) { _logger.LogDebug(ex, "Disposing plugin '{PluginId}' runtime failed.", PluginId); }
            }

            lock (_gate)
            {
                _runtime = null;
                _health = PluginHealthState.Unknown;
                _healthDetail = null;
                // A stop that gave up waiting left the state Stopping: the instance has ended now.
                if (supervisorToken.IsCancellationRequested && _state == PluginRunState.Stopping) _state = PluginRunState.Stopped;
            }
            if (supervisorToken.IsCancellationRequested) return;

            bool failure = error != null || hung.Value;
            string reason = hung.Value ? "Health check failed repeatedly (hung); restarted."
                : error != null ? error.Message
                : "Exited.";
            lock (_gate)
            {
                _lastExitCode = exitCode;
                if (error != null || hung.Value) _lastError = reason;
            }

            string policy = Options.RestartPolicy;
            if (string.Equals(policy, PluginRestartPolicies.Never, StringComparison.OrdinalIgnoreCase) ||
                (!failure && !string.Equals(policy, PluginRestartPolicies.Always, StringComparison.OrdinalIgnoreCase)))
            {
                _logger.LogInformation("Plugin '{PluginId}' ended ({Reason}); restart policy {Policy} does not restart it.", PluginId, reason, policy);
                lock (_gate)
                {
                    _state = failure ? PluginRunState.Failed : PluginRunState.Stopped;
                    _detail = reason;
                }
                return;
            }

            TimeSpan delay;
            lock (_gate)
            {
                if (_time.GetUtcNow() - startedAt >= Options.StableAfter) _consecutiveFailures = 0;
                _consecutiveFailures++;
                _restarts++;
                if (Options.MaxConsecutiveFailures > 0 && _consecutiveFailures >= Options.MaxConsecutiveFailures)
                {
                    _state = PluginRunState.Failed;
                    _detail = $"Crash loop: {_consecutiveFailures} consecutive failures (last: {reason}). Start the plugin again once the cause is fixed.";
                    _logger.LogError("Plugin '{PluginId}' given up after {Failures} consecutive failures: {Reason}", PluginId, _consecutiveFailures, reason);
                    return;
                }
                delay = Options.BackoffFor(_consecutiveFailures);
                _state = PluginRunState.BackingOff;
                _detail = reason;
                _nextRestartUtc = _time.GetUtcNow() + delay;
            }

            _logger.LogWarning("Plugin '{PluginId}' ended ({Reason}); restarting in {Delay:0.###}s (failure {Failures} in a row).",
                PluginId, reason, delay.TotalSeconds, _consecutiveFailures);
            try
            {
                await Task.Delay(delay, _time, supervisorToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The configured interval within what a timer accepts: at least 1 ms, at most one day.</summary>
    private TimeSpan HealthCheckInterval =>
        Options.HealthCheckInterval < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1)
        : Options.HealthCheckInterval > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1)
        : Options.HealthCheckInterval;

    private async Task MonitorHealthAsync(IPluginRuntime runtime, CancellationTokenSource runCts, StrongBox hung)
    {
        int failures = 0;
        var token = runCts.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(HealthCheckInterval, _time, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            PluginHealth health;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(Options.HealthCheckTimeout);
                health = await runtime.CheckHealthAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                health = PluginHealth.Unhealthy(ex is OperationCanceledException ? "Health check timed out." : ex.Message);
            }

            lock (_gate)
            {
                _health = health.State;
                _healthDetail = health.Detail;
            }

            if (health.State == PluginHealthState.Unhealthy)
            {
                failures++;
                if (Options.UnhealthyThreshold > 0 && failures >= Options.UnhealthyThreshold)
                {
                    _logger.LogWarning("Plugin '{PluginId}' failed {Failures} health checks in a row ({Detail}); restarting it.", PluginId, failures, health.Detail);
                    hung.Value = true;
                    await runCts.CancelAsync().ConfigureAwait(false);
                    return;
                }
            }
            else
            {
                failures = 0;
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        lock (_gate)
        {
            // A supervision that outlived the stop (still Stopping) keeps its token source: its loop still observes it.
            if (_loop is { IsCompleted: false }) return;
            _supervisorCts?.Dispose();
            _supervisorCts = null;
        }
    }

    private sealed class StrongBox
    {
        public volatile bool Value;
    }
}
