namespace App.Agent.Daemon.LocalApi;

using System.Collections.Generic;
using System.Linq;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Reporting;
using App.Agent.Daemon.Reporting.Triggers;
using App.Contracts.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// The agent's local HTTP API (port 5998 by default, loopback only unless <c>AGENT_URLS</c> says
/// otherwise). Read-only routes are open; routes that change state or dump diagnostics require the
/// local API key (<see cref="LocalApiKeyFilter"/>). Secrets never leave through this API.
/// </summary>
public static class LocalApiEndpoints
{
    /// <summary>Maps the dashboard, status, diagnostics, control and configuration routes.</summary>
    public static IEndpointRouteBuilder MapLocalApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/", () => Results.Content(AgentDashboardPage.Html, "text/html"));
        app.MapStatusApi();
        app.MapControlApi();
        app.MapConfigApi();
        return app;
    }

    /// <summary><c>GET /api/status</c> (open) and <c>GET /api/diagnostics/dump</c> (key, debug features).</summary>
    public static IEndpointRouteBuilder MapStatusApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/status", (
            HttpContext http,
            SystemInfoService sysService,
            App.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost plcDrivers,
            TelemetryTriggerEngine triggerEngine,
            ConfigurationService configService,
            AgentFeatureFlags flags,
            App.Agent.Daemon.Extensions.IExtensionRegistry extensionRegistry,
            App.Agent.Daemon.Infrastructure.Plugins.IPluginManager pluginManager,
            App.Agent.Daemon.Interfaces.IMqttAgentClient mqttClient,
            App.Agent.Daemon.Interfaces.ITelemetrySpooler spooler,
            TelemetrySanityFilter sanity,
            App.Agent.Daemon.Infrastructure.Persistence.IRecoveryJournal recoveries,
            App.Agent.Daemon.Lifecycle.AgentLifecycleService lifecycle,
            App.Agent.Daemon.Lifecycle.CrashRecorder crashes,
            SystemInfoReporter reporter) =>
        {
            var sysInfo = sysService.GetSystemInfo();
#if HEIMDALL_DEV
            var ads = DevSimulationApi.AdsStatus(http.RequestServices, flags);
            var opcServer = DevSimulationApi.OpcServerStatus(http.RequestServices, flags);
#else
            object? ads = null;
            var opcServer = (Port: 0, IsListening: false, ConnectionsHandled: 0L);
#endif
            var localSpooler = spooler as App.Agent.Daemon.Infrastructure.Spooling.LocalTelemetrySpooler;
            return Results.Ok(new
            {
                // Resilience diagnostics: sanity-check rejections, recovered files, previous-run classification.
                diagnostics = new
                {
                    sanity = new { counters = sanity.Counters, lastIssues = sanity.LastIssues },
                    contributorFailures = reporter.ContributorFailures,
                    spool = new
                    {
                        corruptRecordsSkipped = localSpooler?.CorruptRecordsSkipped ?? 0,
                        evictedRecords = localSpooler?.EvictedRecords ?? 0,
                        rejectedRecords = localSpooler?.RejectedRecords ?? 0
                    },
                    configuration = new { origin = configService.LastLoad?.Origin.ToString(), issues = configService.LastLoad?.Issues.Select(i => i.ToString()) },
                    recoveries = recoveries.Recent,
                    lifecycle = new
                    {
                        sessionId = lifecycle.SessionId,
                        previousRun = lifecycle.PreviousRun,
                        startupBackoffSeconds = lifecycle.StartupBackoff.TotalSeconds,
                        pendingEvents = lifecycle.PendingEvents,
                        eventsDelivered = lifecycle.EventsDelivered
                    },
                    unobservedTaskExceptions = crashes.UnobservedTaskExceptions
                },
                hostname = sysInfo.Hostname,
                machineIdentifier = sysInfo.MachineIdentifier,
                macAddress = sysInfo.MacAddress,
                osVersion = sysInfo.Software.OsVersion,
                hardware = new { cpu = sysInfo.Hardware.Cpu, ram = sysInfo.Hardware.Ram },
                disk = sysInfo.Disk,
                backendUrl = configService.Config.BackendUrl,
                devFeaturesEnabled = flags.EnableDevFeatures,
                debugFeaturesEnabled = flags.EnableDebugFeatures,
                buildFlavor = HeimdallBuild.Flavor,
                // Simulated TwinCAT ADS server (dev builds with dev features on; null otherwise).
                ads,
                // OPC UA: the dev simulation listener plus the configured OPC UA drivers (no simulated values).
                opc = new
                {
                    serverPort = opcServer.Port,
                    serverIsListening = opcServer.IsListening,
                    serverConnectionsHandled = opcServer.ConnectionsHandled,
                    endpointUrl = OpcDrivers(plcDrivers).FirstOrDefault()?.Config.Endpoint ?? string.Empty,
                    isConnected = OpcDrivers(plcDrivers).Any() && OpcDrivers(plcDrivers).All(d => d.GetHealth().Connected),
                    isSimulated = false,
                    nodes = flags.EnableDebugFeatures ? DriverValues(OpcDrivers(plcDrivers)) : new Dictionary<string, object?>()
                },
                // Per-driver health (connection state, last read / publish, error and reconnect counts).
                plcDrivers = plcDrivers.GetHealth(),
                mqtt = new
                {
                    isConnected = mqttClient.IsConnected,
                    brokerHost = mqttClient.BrokerHost,
                    brokerPort = mqttClient.BrokerPort
                },
                spooler = new
                {
                    pendingRecords = spooler.PendingCount,
                    totalSizeBytes = spooler.TotalSizeBytes
                },
                extensionsCount = extensionRegistry.GetActiveComponents().Count,
                pluginsCount = pluginManager.GetInstalledPlugins().Count,
                triggers = new
                {
                    totalEvaluations = triggerEngine.TotalEvaluations,
                    totalReports = triggerEngine.TotalTriggeredReports,
                    lastReason = triggerEngine.LastEvaluationResult?.Reason ?? "None"
                }
            });
        });

        // Verbose diagnostic dump (debug features only; it includes the redacted configuration).
        app.MapGet("/api/diagnostics/dump", (
            HttpContext http,
            SystemInfoService sysService,
            App.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost plcDrivers,
            TelemetryTriggerEngine triggerEngine,
            ConfigurationService configService,
            AgentFeatureFlags flags) =>
        {
            if (!flags.EnableDebugFeatures)
            {
                return Results.Json(
                    new { error = "Diagnostic dump routines are disabled in production mode. Set HEIMDALL_ENABLE_DEBUG=true to enable." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var sysInfo = sysService.GetSystemInfo();
            return Results.Ok(new
            {
                timestampUtc = DateTime.UtcNow,
                system = sysInfo,
                configuration = AgentConfigRedactor.Redact(configService.Config),
#if HEIMDALL_DEV
                adsSimulation = DevSimulationApi.AdsDump(http.RequestServices, flags),
                opcSimulation = DevSimulationApi.OpcDump(http.RequestServices),
#else
                adsSimulation = (object?)null,
                opcSimulation = (object?)null,
#endif
                plcDrivers = plcDrivers.Drivers.Select(d => new { health = d.GetHealth(), values = d.Values.Values }),
                triggers = new
                {
                    triggerEngine.TotalEvaluations,
                    triggerEngine.TotalTriggeredReports,
                    LastResult = triggerEngine.LastEvaluationResult
                }
            });
        }).AddEndpointFilter<LocalApiKeyFilter>();

        return app;
    }

    private static IEnumerable<App.Agent.Daemon.Infrastructure.Plc.IPlcDriver> OpcDrivers(App.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost host) =>
        host.Drivers.Where(d => d.Config.Kind == PlcDriverKinds.OpcUa);

    private static Dictionary<string, object?> DriverValues(IEnumerable<App.Agent.Daemon.Infrastructure.Plc.IPlcDriver> drivers) =>
        drivers.SelectMany(d => d.Values.Values.Select(v => (Key: $"{d.Config.Name}.{v.Field}", v.Value)))
            .ToDictionary(v => v.Key, v => v.Value);

    /// <summary><c>POST /api/trigger-report</c> (key), and in dev builds <c>POST /api/ads/toggle</c> (key, DevSimulationApi.cs).</summary>
    public static IEndpointRouteBuilder MapControlApi(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/trigger-report", (Worker worker) =>
        {
            worker.RequestImmediateReport("Manual on-demand trigger requested from agent web dashboard");
            return Results.Ok(new { success = true, message = "Immediate telemetry dispatch requested." });
        }).AddEndpointFilter<LocalApiKeyFilter>();

#if HEIMDALL_DEV
        app.MapDevSimulationApi();
#endif

        return app;
    }

    /// <summary><c>GET /api/config</c> (open, secrets redacted) and <c>POST /api/config</c> (key; changes <c>BackendUrl</c> only).</summary>
    public static IEndpointRouteBuilder MapConfigApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/config", (ConfigurationService configService) => Results.Json(AgentConfigRedactor.Redact(configService.Config)));

        app.MapPost("/api/config", (ConfigurationService configService, AgentConfig newConfig) =>
        {
            // Validated on a copy: an unusable URL is refused and the active configuration stays untouched.
            if (!configService.TryUpdate(config => config.BackendUrl = newConfig.BackendUrl, out var problems))
            {
                return Results.BadRequest(new { error = "Configuration rejected.", problems = problems.Select(p => p.ToString()) });
            }
            return Results.Ok();
        }).AddEndpointFilter<LocalApiKeyFilter>();

        return app;
    }
}
