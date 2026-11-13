namespace App.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Identity;
using App.Agent.Daemon.Interfaces;
using App.Contracts.Mqtt;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Runs the PLC drivers configured in <c>AgentConfig.PlcDrivers</c> (in every environment; there is
/// no simulation fallback) and publishes each driver's latest good values every
/// <c>PublishIntervalMs</c> as an <c>AdsPlcMemoryBlock</c> on <c>heimdall/devices/{id}/plc_memory</c>
/// (QoS 0, only while the MQTT connection is up: these are live values, not spooled). A changed
/// driver configuration restarts the drivers.
/// </summary>
public sealed class PlcDriverHost : BackgroundService, IPlcDriverHost
{
    private static readonly TimeSpan ConfigCheckInterval = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions SignatureOptions = new() { WriteIndented = false };

    private readonly IConfigurationService _configuration;
    private readonly IPlcDriverFactory _factory;
    private readonly IMqttAgentClient _mqtt;
    private readonly IMachineIdentity _identity;
    private readonly ILogger<PlcDriverHost> _logger;
    private readonly TimeProvider _time;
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
    }

    public IReadOnlyList<IPlcDriver> Drivers
    {
        get { lock (_sync) return _running.Select(r => r.Driver).ToList(); }
    }

    public IReadOnlyList<PlcDriverHealth> GetHealth() => Drivers.Select(d => d.GetHealth()).ToList();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var nextConfigCheck = DateTimeOffset.MinValue;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var now = _time.GetUtcNow();
                if (now >= nextConfigCheck)
                {
                    await ApplyConfigurationAsync(stoppingToken).ConfigureAwait(false);
                    nextConfigCheck = now + ConfigCheckInterval;
                }

                var next = await PublishDueAsync(stoppingToken).ConfigureAwait(false);
                var wait = Min(next, nextConfigCheck) - _time.GetUtcNow();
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
        var signature = JsonSerializer.Serialize(wanted, SignatureOptions);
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

    /// <summary>Publishes every driver whose interval elapsed; returns when the next one is due.</summary>
    public async Task<DateTimeOffset> PublishDueAsync(CancellationToken cancellationToken)
    {
        List<RunningDriver> running;
        lock (_sync) running = _running;

        var now = _time.GetUtcNow();
        var next = now + ConfigCheckInterval;
        foreach (var entry in running)
        {
            var interval = TimeSpan.FromMilliseconds(Math.Max(100, entry.Driver.Config.PublishIntervalMs));
            if (now >= entry.NextPublish)
            {
                entry.NextPublish = now + interval;
                await PublishAsync(entry.Driver, cancellationToken).ConfigureAwait(false);
            }
            next = Min(next, entry.NextPublish);
        }
        return next;
    }

    private async Task PublishAsync(IPlcDriver driver, CancellationToken cancellationToken)
    {
        if (!_mqtt.IsConnected) return;
        var block = PlcMemoryBlockBuilder.Build(driver.Config, driver.Values);
        if (block == null) return;
        try
        {
            var topic = MqttTopics.PlcMemory(_identity.MachineIdentifier);
            if (await _mqtt.PublishProtobufAsync(topic, block, qos: 0, cancellationToken).ConfigureAwait(false))
            {
                driver.RecordPublished(_time.GetUtcNow());
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Publishing PLC values of driver {Driver} failed", driver.Config.Name);
        }
    }

    /// <summary>Stops and disposes every running driver.</summary>
    public async Task StopDriversAsync()
    {
        List<RunningDriver> running;
        lock (_sync)
        {
            running = _running;
            _running = new List<RunningDriver>();
        }
        foreach (var entry in running)
        {
            try
            {
                await entry.Cancellation.CancelAsync().ConfigureAwait(false);
                await entry.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                _logger.LogWarning("PLC driver {Driver} did not stop within 10 s", entry.Driver.Config.Name);
            }
            finally
            {
                entry.Cancellation.Dispose();
                try { await entry.Driver.DisposeAsync().ConfigureAwait(false); }
                catch (Exception ex) { _logger.LogDebug(ex, "Disposing PLC driver {Driver} failed", entry.Driver.Config.Name); }
            }
        }
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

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
        public DateTimeOffset NextPublish { get; set; } = DateTimeOffset.MinValue;
    }
}
