namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Mqtt;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Runs the PLC drivers configured in <c>AgentConfig.PlcDrivers</c> (in every environment; there is
/// no simulation fallback) and publishes each driver's latest good values every
/// <c>PublishIntervalMs</c> as an <c>AdsPlcMemoryBlock</c> on <c>heimdall/devices/{id}/plc_memory</c>
/// (QoS 0, only while the MQTT connection is up: these are live values, not spooled). A changed
/// driver configuration, or a changed agent CA bundle (<c>TrustedCaCertificatesPem</c>), restarts the
/// drivers. Publishing and configuration checks are scheduled on the monotonic clock
/// (<see cref="TimeProvider.GetTimestamp"/>), so a wall-clock step does not pause them.
/// </summary>
public sealed class PlcDriverHost : BackgroundService, IPlcDriverHost
{
    /// <summary>How long stopping all drivers may take together; drivers still running then are left behind.</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan ConfigCheckInterval = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions SignatureOptions = new() { WriteIndented = false };

    private readonly IConfigurationService _configuration;
    private readonly IPlcDriverFactory _factory;
    private readonly IMqttAgentClient _mqtt;
    private readonly IMachineIdentity _identity;
    private readonly ILogger<PlcDriverHost> _logger;
    private readonly TimeProvider _time;
    private readonly long _origin;
    private readonly object _sync = new();
    private List<RunningDriver> _running = new();
    private string _signature = string.Empty;

    public PlcDriverHost(
        IConfigurationService configuration,
        IPlcDriverFactory factory,
        IMqttAgentClient mqtt,
        IMachineIdentity identity,
        ILogger<PlcDriverHost> logger,
        TimeProvider? timeProvider = null)
    {
        _configuration = configuration;
        _factory = factory;
        _mqtt = mqtt;
        _identity = identity;
        _logger = logger;
        _time = timeProvider ?? TimeProvider.System;
        _origin = _time.GetTimestamp();
    }

    /// <summary>Monotonic time since the host was created; schedules never follow wall-clock steps.</summary>
    private TimeSpan Now => _time.GetElapsedTime(_origin);

    public IReadOnlyList<IPlcDriver> Drivers
    {
        get { lock (_sync) return _running.Select(r => r.Driver).ToList(); }
    }

    public IReadOnlyList<PlcDriverHealth> GetHealth() => Drivers.Select(d => d.GetHealth()).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextConfigCheck = TimeSpan.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = Now;
                if (now >= nextConfigCheck)
                {
                    await ApplyConfigurationAsync(stoppingToken).ConfigureAwait(false);
                    nextConfigCheck = now + ConfigCheckInterval;
                }

                var untilPublish = await PublishDueAsync(stoppingToken).ConfigureAwait(false);
                var untilConfigCheck = nextConfigCheck - Now;
                var wait = untilPublish < untilConfigCheck ? untilPublish : untilConfigCheck;
                if (wait < TimeSpan.FromMilliseconds(20)) wait = TimeSpan.FromMilliseconds(20);
                await Task.Delay(wait, _time, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
        finally
        {
            await StopDriversAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Starts, restarts or stops drivers when the enabled driver configuration changed.</summary>
    public async Task ApplyConfigurationAsync(CancellationToken stoppingToken)
    {
        var agentConfig = _configuration.Config;
        var wanted = (agentConfig.PlcDrivers ?? new List<PlcDriverConfig>()).Where(d => d.Enabled).ToList();
        // The agent's CA bundle is part of what a driver runs with (the OPC UA trust list, the PubSub broker
        // trust): a CA rotation pushed by UPDATE_CONFIG restarts the drivers that hold the old bundle.
        var signature = JsonSerializer.Serialize(new DriverSignature(wanted, agentConfig.TrustedCaCertificatesPem), SignatureOptions);
        if (signature == _signature) return;

        await StopDriversAsync().ConfigureAwait(false);
        _signature = signature;

        var started = new List<RunningDriver>();
        foreach (var config in wanted)
        {
            IPlcDriver? driver;
            try
            {
                driver = _factory.Create(config, agentConfig);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "PLC driver {Driver} ({Kind}) could not be created", config.Name, config.Kind);
                continue;
            }
            if (driver == null) continue;

            var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var task = Task.Run(() => driver.RunAsync(cts.Token), CancellationToken.None);
            started.Add(new RunningDriver(driver, cts, task));
            _logger.LogInformation("PLC driver {Driver} ({Kind}) started for {Endpoint} with {Points} point(s)",
                config.Name, config.Kind, config.Endpoint, config.Points.Count);
        }

        lock (_sync) _running = started;
    }

    /// <summary>Publishes every driver whose interval elapsed (monotonic time); returns how long until the next one is due.</summary>
    public async Task<TimeSpan> PublishDueAsync(CancellationToken cancellationToken)
    {
        List<RunningDriver> running;
        lock (_sync) running = _running;

        var now = Now;
        var next = now + ConfigCheckInterval;
        foreach (var entry in running)
        {
            var interval = TimeSpan.FromMilliseconds(Math.Max(100, entry.Driver.Config.PublishIntervalMs));
            if (now >= entry.NextPublish)
            {
                entry.NextPublish = now + interval;
                await PublishAsync(entry.Driver, cancellationToken).ConfigureAwait(false);
            }
            if (entry.NextPublish < next) next = entry.NextPublish;
        }
        return next - Now;
    }

    private async Task PublishAsync(IPlcDriver driver, CancellationToken cancellationToken)
    {
        if (!_mqtt.IsConnected) return;
        var block = PlcMemoryBlockBuilder.Build(driver.Config, driver.Values);
        if (block == null) return;
        try
        {
            var topic = MqttTopics.PlcMemory(_identity.MachineIdentifier);
            // An all-bad block (no field) tells the backend to clear the block's values; it publishes no values.
            if (await _mqtt.PublishProtobufAsync(topic, block, qos: 0, cancellationToken).ConfigureAwait(false)
                && PlcMemoryBlockBuilder.CarriesValues(block))
            {
                driver.RecordPublished(_time.GetUtcNow());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Publishing PLC values of driver {Driver} failed", driver.Config.Name);
        }
    }

    /// <summary>
    /// Stops and disposes every running driver: all are cancelled first and then awaited together, within
    /// <see cref="StopTimeout"/> in all, so a driver that is slow to close (an unreachable OPC UA server, a
    /// Modbus connect in progress) delays neither the others nor, for longer than that, publishing.
    /// </summary>
    public async Task StopDriversAsync()
    {
        List<RunningDriver> running;
        lock (_sync)
        {
            running = _running;
            _running = new List<RunningDriver>();
        }
        if (running.Count == 0) return;

        foreach (var entry in running)
        {
            try
            {
                await entry.Cancellation.CancelAsync().ConfigureAwait(false);
            }
            catch (AggregateException ex)
            {
                _logger.LogDebug(ex, "Cancelling PLC driver {Driver} failed", entry.Driver.Config.Name);
            }
        }

        try
        {
            await Task.WhenAll(running.Select(r => r.Task)).WaitAsync(StopTimeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            foreach (var entry in running.Where(r => !r.Task.IsCompleted))
            {
                _logger.LogWarning("PLC driver {Driver} did not stop within {Seconds} s", entry.Driver.Config.Name, StopTimeout.TotalSeconds);
            }
        }
        catch (Exception ex)
        {
            // RunAsync does not throw for connection errors; whatever else ended a driver is logged.
            _logger.LogDebug(ex, "A PLC driver ended with an error while stopping");
        }

        await Task.WhenAll(running.Select(DisposeDriverAsync)).ConfigureAwait(false);
    }

    private async Task DisposeDriverAsync(RunningDriver entry)
    {
        entry.Cancellation.Dispose();
        try
        {
            await entry.Driver.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Disposing PLC driver {Driver} failed", entry.Driver.Config.Name);
        }
    }

    private sealed record DriverSignature(List<PlcDriverConfig> Drivers, string? TrustedCaCertificatesPem);

    private sealed class RunningDriver
    {
        public RunningDriver(IPlcDriver driver, CancellationTokenSource cancellation, Task task)
        {
            Driver = driver;
            Cancellation = cancellation;
            Task = task;
        }

        public IPlcDriver Driver { get; }
        public CancellationTokenSource Cancellation { get; }
        public Task Task { get; }
        /// <summary>When the next publish is due, on the host's monotonic clock (<c>MinValue</c>: at once).</summary>
        public TimeSpan NextPublish { get; set; } = TimeSpan.MinValue;
    }
}
