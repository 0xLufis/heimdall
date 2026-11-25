namespace Heimdall.Agent.Daemon.LocalApi;

using System.Collections.Generic;
using System.Linq;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Reporting;
using Heimdall.Agent.Daemon.Reporting.Triggers;
using Heimdall.Contracts.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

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
        app.MapPluginApi();
        return app;
    }

    /// <summary><c>GET /api/status</c> (open), and in dev builds <c>GET /api/diagnostics/dump</c> (key, debug features; DebugDiagnosticsApi.cs).</summary>
    public static IEndpointRouteBuilder MapStatusApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/status", (
            HttpContext http,
            SystemInfoService sysService,
            Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost plcDrivers,
            TelemetryTriggerEngine triggerEngine,
            ConfigurationService configService,
            AgentFeatureFlags flags,
            Heimdall.Agent.Daemon.Extensions.IExtensionRegistry extensionRegistry,
            Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginManager pluginManager,
            Heimdall.Agent.Daemon.Interfaces.IMqttAgentClient mqttClient,
            Heimdall.Agent.Daemon.Interfaces.ITelemetrySpooler spooler,
            TelemetrySanityFilter sanity,
            Heimdall.Agent.Daemon.Infrastructure.Persistence.IRecoveryJournal recoveries,
            Heimdall.Agent.Daemon.Lifecycle.AgentLifecycleService lifecycle,
            Heimdall.Agent.Daemon.Lifecycle.CrashRecorder crashes,
            Heimdall.Agent.Daemon.Infrastructure.FileSystem.RecipeEventOutbox recipeOutbox,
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
            var localSpooler = spooler as Heimdall.Agent.Daemon.Infrastructure.Spooling.LocalTelemetrySpooler;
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
                    // Recipe change events queued for the backend (RecipeEventOutbox).
                    recipeEvents = new
                    {
                        pending = recipeOutbox.PendingEvents,
                        delivered = recipeOutbox.DeliveredEvents,
                        dropped = recipeOutbox.DroppedEvents,
                        setAside = recipeOutbox.SetAsideEvents
                    },
                    unobservedTaskExceptions = crashes.UnobservedTaskExceptions
                },
                hostname = sysInfo.Hostname,
                machineIdentifier = sysInfo.MachineIdentifier,
                macAddress = sysInfo.MacAddress,
                osVersion = sysInfo.Software?.OsVersion,
                hardware = new { cpu = sysInfo.Hardware?.Cpu, ram = sysInfo.Hardware?.Ram },
                disk = sysInfo.Disk,
                backendUrl = configService.Config.BackendUrl,
                devFeaturesEnabled = flags.EnableDevFeatures,
                debugFeaturesEnabled = flags.EnableDebugFeatures,
                buildFlavor = HeimdallBuild.Flavor,
                // Simulated TwinCAT ADS server (dev builds with dev features on; null otherwise).
                ads,
                // OPC UA: the dev simulation listener plus the configured OPC UA drivers (live node values: debug features, dev builds only).
                opc = new
                {
                    serverPort = opcServer.Port,
                    serverIsListening = opcServer.IsListening,
                    serverConnectionsHandled = opcServer.ConnectionsHandled,
                    endpointUrl = OpcDrivers(plcDrivers).FirstOrDefault()?.Config.Endpoint ?? string.Empty,
                    isConnected = OpcDrivers(plcDrivers).Any() && OpcDrivers(plcDrivers).All(d => d.GetHealth().Connected),
                    isSimulated = false,
#if HEIMDALL_DEV
                    nodes = DebugDiagnosticsApi.OpcNodeValues(OpcDrivers(plcDrivers), flags)
#else
                    nodes = new Dictionary<string, object?>()
#endif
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
                plugins = http.RequestServices.GetService(typeof(Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginHost)) is Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginHost pluginHost
                    ? pluginHost.GetStatuses().Select(p => new { p.PluginId, p.Version, p.Kind, State = p.State.ToString(), Health = p.Health.ToString(), p.Enabled, p.Restarts })
                    : null,
                triggers = new
                {
                    totalEvaluations = triggerEngine.TotalEvaluations,
                    totalReports = triggerEngine.TotalTriggeredReports,
                    lastReason = triggerEngine.LastEvaluationResult?.Reason ?? "None"
                }
            });
        });

#if HEIMDALL_DEV
        // Verbose diagnostic dump (debug features: dev builds only, DebugDiagnosticsApi.cs).
        app.MapDiagnosticsDumpApi();
#endif

        return app;
    }

    private static IEnumerable<Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriver> OpcDrivers(Heimdall.Agent.Daemon.Infrastructure.Plc.IPlcDriverHost host) =>
        host.Drivers.Where(d => d.Config.Kind == PlcDriverKinds.OpcUa);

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
        app.MapGet("/api/config", (ConfigurationService configService, HttpContext http) =>
        {
            // Plugin values are redacted by each plugin's schema; without one, every value is.
            var plugins = http.RequestServices.GetService<Heimdall.Agent.Daemon.Infrastructure.Plugins.IPluginManager>();
            return Results.Json(AgentConfigRedactor.Redact(configService.Config, id => plugins?.Find(id)?.Manifest.ConfigurationSchema));
        });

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
