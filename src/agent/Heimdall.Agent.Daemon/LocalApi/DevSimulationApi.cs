#if HEIMDALL_DEV
// Dev-only (HEIMDALL_DEV, Directory.Build.props): a release build has no simulation servers, so neither
// these status sections nor POST /api/ads/toggle exist there.
namespace Heimdall.Agent.Daemon.LocalApi;

using System;
using System.Collections.Generic;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
using Heimdall.Agent.Daemon.Infrastructure.Opc;
using Heimdall.Contracts.Configuration;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Local API pieces of the dev-only industrial OT simulation (TwinCAT ADS server, minimal OPC UA server).
/// Each is also gated at run time by <see cref="AgentFeatureFlags.EnableDevFeatures"/>.
/// </summary>
internal static class DevSimulationApi
{
    /// <summary>The <c>ads</c> section of <c>GET /api/status</c>; null when dev features are off.</summary>
    public static object? AdsStatus(IServiceProvider services, AgentFeatureFlags flags)
    {
        if (!flags.EnableDevFeatures) return null;
        var adsServer = services.GetRequiredService<AdsSimulationServer>();
        return new
        {
            amsNetId = adsServer.AmsNetId,
            amsPort = adsServer.AmsPort,
            port = adsServer.Port,
            state = AdsStateName(adsServer.CurrentAdsState),
            requestsHandled = adsServer.TotalRequestsHandled,
            symbols = flags.EnableDebugFeatures ? (IReadOnlyDictionary<string, object>)adsServer.SimulatedVariables : new Dictionary<string, object>()
        };
    }

    /// <summary>Port, listening state and handled connections of the simulated OPC UA server (zeros when dev features are off).</summary>
    public static (int Port, bool IsListening, long ConnectionsHandled) OpcServerStatus(IServiceProvider services, AgentFeatureFlags flags)
    {
        if (!flags.EnableDevFeatures) return (0, false, 0L);
        var opcServer = services.GetRequiredService<MinimalOpcServer>();
        return (opcServer.Port, opcServer.IsListening, opcServer.TotalConnectionsHandled);
    }

    /// <summary>The <c>adsSimulation</c> section of the diagnostic dump; null when dev features are off.</summary>
    public static object? AdsDump(IServiceProvider services, AgentFeatureFlags flags)
    {
        if (!flags.EnableDevFeatures) return null;
        var adsServer = services.GetRequiredService<AdsSimulationServer>();
        return new
        {
            adsServer.Port,
            adsServer.AmsNetId,
            adsServer.AmsPort,
            adsServer.CurrentAdsState,
            adsServer.TotalRequestsHandled,
            Variables = adsServer.SimulatedVariables
        };
    }

    /// <summary>The <c>opcSimulation</c> section of the diagnostic dump.</summary>
    public static object OpcDump(IServiceProvider services)
    {
        var opcServer = services.GetRequiredService<MinimalOpcServer>();
        return new
        {
            opcServer.Port,
            opcServer.IsListening,
            opcServer.TotalConnectionsHandled
        };
    }

    /// <summary><c>POST /api/ads/toggle</c> (key): toggles the simulated TwinCAT ADS RUN/STOP state (dev features only).</summary>
    public static IEndpointRouteBuilder MapDevSimulationApi(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/ads/toggle", (AdsSimulationServer adsServer, Worker worker, AgentFeatureFlags flags) =>
        {
            if (!flags.EnableDevFeatures)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            adsServer.CurrentAdsState = adsServer.CurrentAdsState == AdsStates.Run
                ? AdsStates.Stop
                : AdsStates.Run;

            worker.RequestImmediateReport($"ADS State changed to {(adsServer.CurrentAdsState == AdsStates.Run ? "RUN" : "STOP")}");
            return Results.Ok(new { success = true, state = adsServer.CurrentAdsState });
        }).AddEndpointFilter<LocalApiKeyFilter>();

        return app;
    }

    private static string AdsStateName(ushort state) => state switch
    {
        AdsStates.Run => "RUN",
        AdsStates.Stop => "STOP",
        _ => $"State_{state}"
    };
}
#endif
