namespace Heimdall.Agent.Daemon;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
#if HEIMDALL_DEV
using Heimdall.Agent.Daemon.Infrastructure.Opc;
#endif
using Heimdall.Agent.Daemon.Reporting.Triggers;

/// <summary>
/// Background worker driving trigger-based endpoint telemetry reporting, the dev-only Beckhoff
/// TwinCAT ADS simulation (dev builds only: <c>HEIMDALL_DEV</c>), and command processing. Real PLC values are published by
/// <see cref="Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverHost"/>; the worker only reports the
/// drivers' health in the system report.
/// </summary>
public sealed class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly ISystemInfoService _systemInfoService;
    private readonly ISystemInfoReporter _systemInfoReporter;
    private readonly ICommandHandler _commandHandler;
#if HEIMDALL_DEV
    private readonly IAdsSimulationServer _adsServer;
    private readonly IMinimalOpcServer _opcServer;
    private readonly IAdsMemoryReporter? _adsMemoryReporter;
#endif
    private readonly ITelemetryTriggerEngine _triggerEngine;
    private readonly Heimdall.Contracts.Configuration.AgentFeatureFlags _featureFlags;
    private readonly IMqttAgentClient? _mqttClient;
    private readonly Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost? _plcDrivers;

    private DateTimeOffset _lastReportedTime = DateTimeOffset.MinValue;
    private ushort _lastAdsState = AdsStates.Run;
    // A pending on-demand report: its reason, or null. Written by HTTP threads, taken by the loop.
    private string? _forceReportReason;
    private readonly SemaphoreSlim _wakeUp = new(0, 1);
    private readonly Heimdall.Agent.Daemon.Lifecycle.IAgentLifecycle? _lifecycle;

#if HEIMDALL_DEV
    public IAdsSimulationServer AdsServer => _adsServer;
    public IMinimalOpcServer OpcServer => _opcServer;
    public IAdsMemoryReporter? AdsMemoryReporter => _adsMemoryReporter;
#endif
    public ITelemetryTriggerEngine TriggerEngine => _triggerEngine;
    public Heimdall.Contracts.Configuration.AgentFeatureFlags FeatureFlags => _featureFlags;
    public IMqttAgentClient? MqttClient => _mqttClient;

    public Worker(
        ILogger<Worker> logger,
        ISystemInfoService systemInfoService,
        ISystemInfoReporter systemInfoReporter,
        ICommandHandler commandHandler,
#if HEIMDALL_DEV
        IAdsSimulationServer? adsServer = null,
        IMinimalOpcServer? opcServer = null,
        IAdsMemoryReporter? adsMemoryReporter = null,
#endif
        ITelemetryTriggerEngine? triggerEngine = null,
        Heimdall.Contracts.Configuration.AgentFeatureFlags? featureFlags = null,
        IMqttAgentClient? mqttClient = null,
        Heimdall.Agent.Daemon.Lifecycle.IAgentLifecycle? lifecycle = null,
        Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost? plcDrivers = null)
    {
        _plcDrivers = plcDrivers;
        _lifecycle = lifecycle;
        _logger = logger;
        _systemInfoService = systemInfoService;
        _systemInfoReporter = systemInfoReporter;
        _commandHandler = commandHandler;

#if HEIMDALL_DEV
        _adsServer = adsServer ?? new AdsSimulationServer();
        _opcServer = opcServer ?? new MinimalOpcServer();
        _adsMemoryReporter = adsMemoryReporter;
#endif
        _triggerEngine = triggerEngine ?? new TelemetryTriggerEngine();
        _featureFlags = featureFlags ?? Heimdall.Contracts.Configuration.AgentFeatureFlags.FromEnvironment();
        _mqttClient = mqttClient;
    }

    /// <summary>
    /// Executes one server command and reports its outcome on the events channel
    /// (<see cref="Heimdall.Agent.Daemon.CommandHandling.CommandResultReport"/>), so the backend learns whether a delivered
    /// command was executed, failed or rejected (for example because this PC's clock is off).
    /// </summary>
    private async Task ExecuteCommandAsync(Heimdall.Shared.Protos.ServerCommand command, string machineIdentifier, string hostname, CancellationToken cancellationToken)
    {
        CommandExecutionResult result;
        try
        {
            result = await _commandHandler.HandleCommandAsync(command);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // One command must not cost the others of its batch: the backend has already marked them delivered.
            _logger.LogError(ex, "Command {CommandType} failed with an exception", command.Type);
            result = new CommandExecutionResult(false, $"The agent failed to execute the command ({ex.GetType().Name}: {ex.Message})",
                Heimdall.Contracts.Errors.ErrorCode.InternalError);
        }
        // The message can be a plugin's output (review plugins-20): the log gets its start only.
        string loggedMessage = result.Message is { Length: > 2000 } message ? Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(message, 2000) + $"... ({message.Length} characters)" : result.Message;
        _logger.LogInformation("Command execution result: {CommandType} -> Success={Success}, Message={Message}",
            command.Type, result.Success, loggedMessage);
        await ReportCommandResultAsync(command, result, machineIdentifier, hostname, cancellationToken);
    }

    private async Task ReportCommandResultAsync(Heimdall.Shared.Protos.ServerCommand command, CommandExecutionResult result,
        string machineIdentifier, string hostname, CancellationToken cancellationToken)
    {
        if (_mqttClient == null || string.IsNullOrWhiteSpace(machineIdentifier)) return;
        try
        {
            var report = Heimdall.Agent.Daemon.CommandHandling.CommandResultReport.Build(machineIdentifier, hostname, command, result, DateTimeOffset.UtcNow);
            if (!await _mqttClient.PublishProtobufAsync(Heimdall.Contracts.Mqtt.MqttTopics.Events(machineIdentifier), report, 1, cancellationToken))
            {
                _logger.LogDebug("The result of command {CommandType} could not be published (broker unavailable).", command.Type);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Publishing the result of command {CommandType} failed", command.Type);
        }
    }

    /// <summary>
    /// Asks for a report now: the loop wakes from its 10 s wait and reports with this reason. A request that
    /// arrives while a report is being sent is kept for the next one.
    /// </summary>
    public void RequestImmediateReport(string reason = "On-demand telemetry requested")
    {
        Volatile.Write(ref _forceReportReason, reason);
        try
        {
            if (_wakeUp.CurrentCount == 0) _wakeUp.Release();
        }
        catch (SemaphoreFullException)
        {
            // Another request woke the loop already.
        }
        catch (ObjectDisposedException)
        {
            // Stopping.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Crash-loop back-off: when the last runs kept dying right after start, do not hammer the
        // collectors (and whatever made them crash) at full speed again.
        var backoff = _lifecycle?.StartupBackoff ?? TimeSpan.Zero;
        if (backoff > TimeSpan.Zero)
        {
            Heimdall.Agent.Daemon.Lifecycle.AgentActivity.Set("start-up back-off");
            _logger.LogWarning("Delaying collectors by {Backoff} after repeated abnormal ends of the agent.", backoff);
            await Task.Delay(backoff, stoppingToken);
        }

#if HEIMDALL_DEV
        // Start industrial OT simulation services only when development features are enabled
        if (_featureFlags.EnableDevFeatures)
        {
            try
            {
                _adsServer.Start();
                _opcServer.Start();
                _logger.LogInformation("Industrial OT mock simulation servers initialized in Development mode (ADS: port {AdsPort}, OPC Server: port {OpcPort})",
                    _adsServer.Port, _opcServer.Port);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error starting industrial OT simulation services");
            }
        }
        else
        {
            _logger.LogInformation("Production mode active: Industrial OT mock simulation servers (TwinCAT ADS, Minimal OPC UA) are disabled (EnableDevFeatures = false).");
        }
#endif

        if (_mqttClient != null)
        {
            try
            {
                var initialSysInfo = _systemInfoService.GetSystemInfo();
                await _mqttClient.EnsureConnectedAsync(stoppingToken);
                await _mqttClient.SubscribeToCommandsAsync(initialSysInfo.MachineIdentifier, command =>
                    ExecuteCommandAsync(command, initialSysInfo.MachineIdentifier, initialSysInfo.Hostname, stoppingToken), stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Initial MQTT connection/command subscription deferred to reporter loop.");
            }
        }

        // Initial spread delay to prevent thundering herd
        await Task.Delay(Random.Shared.Next(0, 3000), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Taken before the report, so a request that arrives while it is sent is not cleared with it.
            string? forceReason = Interlocked.Exchange(ref _forceReportReason, null);
            try
            {
                Heimdall.Agent.Daemon.Lifecycle.AgentActivity.Set("collecting system info");
                var systemInfo = _systemInfoService.GetSystemInfo();

                // Populate Industrial OT telemetry (ADS: dev simulation; OPC UA and drivers: real connections)
                var driverHealth = _plcDrivers?.GetHealth() ?? Array.Empty<Heimdall.Agent.Daemon.Infrastructure.Plc.PlcDriverHealth>();
                var opcDrivers = _plcDrivers?.Drivers.Where(d => d.Config.Kind == Heimdall.Agent.Daemon.Configuration.PlcDriverKinds.OpcUa).ToList()
                    ?? new List<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriver>();
                // The simulated ADS state and symbols exist only in dev builds; a release build reports the
                // simulation as DISABLED and evaluates the triggers against a steady RUN state.
#if HEIMDALL_DEV
                ushort currentAdsState = _adsServer.CurrentAdsState;
                IReadOnlyDictionary<string, object> plcVariables = _adsServer.SimulatedVariables;
                bool simulating = _featureFlags.EnableDevFeatures;
#else
                ushort currentAdsState = AdsStates.Run;
                IReadOnlyDictionary<string, object> plcVariables = new Dictionary<string, object>();
                const bool simulating = false;
#endif
                var industrialOt = new IndustrialOtData
                {
#if HEIMDALL_DEV
                    AdsAmsNetId = simulating ? $"{_adsServer.AmsNetId}:{_adsServer.AmsPort}" : string.Empty,
                    AdsPort = simulating ? _adsServer.Port : 0,
#else
                    AdsAmsNetId = string.Empty,
                    AdsPort = 0,
#endif
                    AdsState = simulating ? (currentAdsState == AdsStates.Run ? "RUN" :
                               currentAdsState == AdsStates.Stop ? "STOP" :
                               $"State_{currentAdsState}") : "DISABLED",
                    AdsSymbols = simulating ? new Dictionary<string, object>(plcVariables) : new Dictionary<string, object>(),
                    OpcEndpoint = opcDrivers.FirstOrDefault()?.Config.Endpoint ?? string.Empty,
                    OpcConnected = opcDrivers.Count > 0 && opcDrivers.All(d => d.GetHealth().Connected),
                    OpcNodes = Heimdall.Agent.Daemon.Infrastructure.Plc.OpcNodeMap.Build(opcDrivers, goodOnly: true),
                    PlcDrivers = driverHealth.ToList()
                };
                systemInfo.IndustrialOt = industrialOt;

                // Build trigger context
                var triggerContext = new TriggerContext
                {
                    CurrentSystemInfo = systemInfo,
                    CurrentAdsState = currentAdsState,
                    PreviousAdsState = _lastAdsState,
                    PlcVariables = plcVariables,
                    LastReportedTime = _lastReportedTime,
                    ForceReport = forceReason != null,
                    ForceReason = forceReason
                };

                // Evaluate triggers to decide whether and what to report
                var triggerEvaluation = _triggerEngine.Evaluate(triggerContext);

                if (triggerEvaluation.Triggered)
                {
                    industrialOt.LastTriggerReason = triggerEvaluation.Reason;
                    industrialOt.TriggerPriority = triggerEvaluation.Priority.ToString();

                    _logger.LogInformation("Reporting triggered [{Priority}]: {Reason}",
                        triggerEvaluation.Priority, triggerEvaluation.Reason);

                    // Selective Data Slice Filtering: a slice no trigger asked for is left out (null, so its
                    // contributors send nothing and the report does not declare it complete). An empty object
                    // here used to blank the stored hardware / software and delete the drivers on the backend.
                    if (!triggerEvaluation.SlicesToReport.IncludeHardware)
                    {
                        systemInfo.Hardware = null;
                    }
                    if (!triggerEvaluation.SlicesToReport.IncludeSoftware)
                    {
                        systemInfo.Software = null;
                    }

                    // Dispatch via MQTT / spooler and process returned commands
                    Heimdall.Agent.Daemon.Lifecycle.AgentActivity.Set("reporting system info");
                    var response = await _systemInfoReporter.ReportInfoAsync(systemInfo);

                    _lastReportedTime = DateTimeOffset.UtcNow;
                    _lastAdsState = currentAdsState;

                    if (response != null && response.Commands.Any())
                    {
                        foreach (var command in response.Commands)
                        {
                            await ExecuteCommandAsync(command, systemInfo.MachineIdentifier, systemInfo.Hostname, stoppingToken);
                        }
                    }

#if HEIMDALL_DEV
                    // Dispatch simulated ADS PLC memory telemetry via Protobuf over MQTT (dev builds only)
                    if (_adsMemoryReporter != null && _featureFlags.EnableDevFeatures)
                    {
                        Heimdall.Agent.Daemon.Lifecycle.AgentActivity.Set("reporting PLC memory");
                        await _adsMemoryReporter.ReportPlcMemoryAsync(systemInfo.MachineIdentifier, stoppingToken);
                    }
#endif
                    Heimdall.Agent.Daemon.Lifecycle.AgentActivity.Set("idle");
                }
                else
                {
                    _logger.LogDebug("Trigger evaluation: No conditions met. Telemetry payload omitted to conserve bandwidth.");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in worker execution loop");
                // The on-demand report did not go out: keep the request unless a newer one replaced it.
                if (forceReason != null) Interlocked.CompareExchange(ref _forceReportReason, forceReason, null);
            }

            // Polling cycle: 10s evaluation interval with +/- 10% jitter, cut short by RequestImmediateReport
            int baseDelayMs = 10000;
            int jitterMs = Random.Shared.Next(-1000, 1000);
            await _wakeUp.WaitAsync(baseDelayMs + jitterMs, stoppingToken);
        }

#if HEIMDALL_DEV
        if (_featureFlags.EnableDevFeatures)
        {
            _adsServer.Stop();
            _opcServer.Stop();
        }
#endif
    }

    public override void Dispose()
    {
        // The simulators' Dispose and SemaphoreSlim.Dispose do not throw (the Stop paths catch the
        // socket and token races themselves), so no guard is needed here.
#if HEIMDALL_DEV
        _adsServer?.Dispose();
        _opcServer?.Dispose();
#endif
        _wakeUp.Dispose();
        base.Dispose();
    }
}
