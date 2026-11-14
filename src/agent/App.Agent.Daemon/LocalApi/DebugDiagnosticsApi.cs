#if HEIMDALL_DEV
// Debug features of the local API, compiled only into dev builds (HEIMDALL_DEV, Directory.Build.props; debug
// features share the dev features' build flag): a release build has neither GET /api/diagnostics/dump nor the
// live OPC UA node values in GET /api/status.
namespace App.Agent.Daemon.LocalApi;

using System;
using System.Collections.Generic;
using System.Linq;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Plc;
using App.Agent.Daemon.Reporting;
using App.Agent.Daemon.Reporting.Triggers;
using App.Contracts.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// Local API debug routines. Each is also gated at run time by <see cref="AgentFeatureFlags.EnableDebugFeatures"/>
/// (<c>HEIMDALL_ENABLE_DEBUG</c>).
/// </summary>
internal static class DebugDiagnosticsApi
{
    /// <summary>The <c>opc.nodes</c> section of <c>GET /api/status</c>: live values of the OPC UA drivers (empty when debug features are off).</summary>
    public static Dictionary<string, object?> OpcNodeValues(IEnumerable<IPlcDriver> opcDrivers, AgentFeatureFlags flags) =>
        !flags.EnableDebugFeatures
            ? new Dictionary<string, object?>()
            : opcDrivers.SelectMany(d => d.Values.Values.Select(v => (Key: $"{d.Config.Name}.{v.Field}", v.Value)))
                .ToDictionary(v => v.Key, v => v.Value);

    /// <summary><c>GET /api/diagnostics/dump</c> (key): verbose diagnostic dump, including the redacted configuration.</summary>
    public static IEndpointRouteBuilder MapDiagnosticsDumpApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/diagnostics/dump", (
            HttpContext http,
            SystemInfoService sysService,
            IPlcDriverHost plcDrivers,
            TelemetryTriggerEngine triggerEngine,
            ConfigurationService configService,
            AgentFeatureFlags flags) =>
        {
            if (!flags.EnableDebugFeatures)
            {
                return Results.Json(
                    new { error = "Diagnostic dump routines are disabled. Set HEIMDALL_ENABLE_DEBUG=true to enable." },
                    statusCode: StatusCodes.Status403Forbidden);
            }

            var sysInfo = sysService.GetSystemInfo();
            return Results.Ok(new
            {
                timestampUtc = DateTime.UtcNow,
                system = sysInfo,
                configuration = AgentConfigRedactor.Redact(configService.Config),
                adsSimulation = DevSimulationApi.AdsDump(http.RequestServices, flags),
                opcSimulation = DevSimulationApi.OpcDump(http.RequestServices),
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
}
#endif
