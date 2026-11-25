namespace Heimdall.Agent.Daemon.LocalApi;

using System.Linq;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

/// <summary>
/// Plugin status and control on the local API. Reads are open (statuses and manifests carry no secrets;
/// configuration is returned with secret values replaced by <c>***</c>); everything that changes state, and
/// the kiosk screenshot, requires the local API key (<see cref="LocalApiKeyFilter"/>).
/// <list type="bullet">
/// <item><c>GET /api/plugins</c>, <c>GET /api/plugins/{id}</c></item>
/// <item><c>POST /api/plugins/{id}/start|stop|restart|rollback</c>, <c>PUT /api/plugins/{id}/settings</c> <c>{ enabled, configuration }</c>,
/// <c>POST /api/plugins/{id}/actions/{action}</c> (key)</item>
/// <item><c>GET /api/kiosk</c>, <c>GET /api/kiosk/launch-spec</c> (open, never carries the token), <c>GET /api/kiosk/screenshot</c> (key, PNG)</item>
/// </list>
/// </summary>
public static class PluginLocalApi
{
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public sealed record PluginSettingsRequest(bool? Enabled, JsonObject? Configuration);

    public static IEndpointRouteBuilder MapPluginApi(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/plugins", (IPluginHost host) => Results.Json(host.GetStatuses(), JsonOptions));

        app.MapGet("/api/plugins/{id}", (string id, IPluginHost host, IPluginManager manager) =>
        {
            if (PluginIds.Canonicalize(id) is not { } pluginId) return InvalidPluginId(id);
            id = pluginId;
            var descriptor = manager.Find(id);
            if (descriptor == null) return NotFound(id);
            var problems = new List<string>();
            var configuration = manager.ResolveConfiguration(descriptor, problems);
            return Results.Json(new
            {
                status = host.GetStatus(id),
                manifest = descriptor.Manifest,
                configuration = PluginManifestRules.Redact(descriptor.Manifest.ConfigurationSchema, configuration),
                configurationProblems = problems
            }, JsonOptions);
        });

        app.MapPost("/api/plugins/{id}/start", async (string id, IPluginHost host) =>
                PluginIds.Canonicalize(id) is { } pluginId ? Result(await host.StartAsync(pluginId)) : InvalidPluginId(id))
            .AddEndpointFilter<LocalApiKeyFilter>();
        app.MapPost("/api/plugins/{id}/stop", async (string id, IPluginHost host) =>
                PluginIds.Canonicalize(id) is { } pluginId ? Result(await host.StopAsync(pluginId)) : InvalidPluginId(id))
            .AddEndpointFilter<LocalApiKeyFilter>();
        app.MapPost("/api/plugins/{id}/restart", async (string id, IPluginHost host) =>
                PluginIds.Canonicalize(id) is { } pluginId ? Result(await host.RestartAsync(pluginId)) : InvalidPluginId(id))
            .AddEndpointFilter<LocalApiKeyFilter>();
        app.MapPost("/api/plugins/{id}/rollback", async (string id, IPluginManager manager, IPluginHost host) =>
        {
            if (PluginIds.Canonicalize(id) is not { } pluginId) return InvalidPluginId(id);
            id = pluginId;
            var rollback = await manager.RollbackAsync(id);
            return Result(new PluginOperationResult(rollback.Success, rollback.Message ?? string.Empty, host.GetStatus(id), rollback.ErrorCode));
        }).AddEndpointFilter<LocalApiKeyFilter>();

        app.MapPut("/api/plugins/{id}/settings", async (string id, PluginSettingsRequest request, IPluginManager manager, IPluginHost host) =>
        {
            if (PluginIds.Canonicalize(id) is not { } pluginId) return InvalidPluginId(id);
            id = pluginId;
            var result = await manager.ConfigureAsync(id, request.Enabled, request.Configuration);
            if (result.Success) await host.ReconcileAsync();
            return Result(result with { Status = host.GetStatus(id) });
        }).AddEndpointFilter<LocalApiKeyFilter>();

        app.MapPost("/api/plugins/{id}/actions/{action}", async (string id, string action, HttpContext http, IPluginHost host, CancellationToken ct) =>
        {
            if (PluginIds.Canonicalize(id) is not { } pluginId) return InvalidPluginId(id);
            id = pluginId;
            JsonObject? arguments = null;
            if (http.Request.ContentLength is > 0)
            {
                try { arguments = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct) as JsonObject; }
                catch (JsonException) { return Results.BadRequest(new ApiError(ErrorCode.InvalidPayload, "Arguments must be a JSON object.")); }
            }
            var result = await host.InvokeActionAsync(id, action, arguments, ct);
            if (result.Success && result.Content != null) return Results.File(result.Content, result.ContentType ?? "application/octet-stream");
            return Result(result);
        }).AddEndpointFilter<LocalApiKeyFilter>();

        // --- Kiosk browser -------------------------------------------------------------------------
        app.MapGet("/api/kiosk", (IPluginHost host) =>
            host.GetStatus(KioskBrowserPlugin.PluginId) is { } status ? Results.Json(status, JsonOptions) : NotFound(KioskBrowserPlugin.PluginId));

        // Open: the spec never carries the token (the agent navigates the tray's window to it over DevTools), so the
        // tray sends no local API key here (review plugins-09).
        app.MapGet("/api/kiosk/launch-spec", (HttpContext http, IPluginManager manager, KioskBrowserPlugin kiosk,
            IPluginSecretProvider secrets, ConfigurationService configService) =>
        {
            var descriptor = manager.Find(KioskBrowserPlugin.PluginId);
            if (descriptor == null) return NotFound(KioskBrowserPlugin.PluginId);
            var configuration = manager.ResolveConfiguration(descriptor, new List<string>());
            bool tokenSecretAllowed = PluginCapabilityPolicy.Covers(configService.Config.AllowedPluginCapabilities ?? new List<string>(),
                $"{PluginCapabilityNames.Secret}:{KioskBrowserPlugin.TokenSecretName}");
            string? environmentToken = tokenSecretAllowed ? secrets.GetSecret(KioskBrowserPlugin.TokenSecretName) : null;
            var spec = kiosk.BuildLaunchSpec(configuration, manager.IsEnabled(descriptor), environmentToken);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Json(spec, JsonOptions);
        });

        app.MapGet("/api/kiosk/screenshot", async (IPluginHost host, CancellationToken ct) =>
        {
            var result = await host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "screenshot", null, ct);
            return result.Success && result.Content != null
                ? Results.File(result.Content, "image/png")
                : Result(result);
        }).AddEndpointFilter<LocalApiKeyFilter>();

        return app;
    }

    private static IResult NotFound(string id) =>
        Results.Json(new ApiError(ErrorCode.PluginNotFound, $"Plugin '{id}' is not installed."), statusCode: StatusCodes.Status404NotFound);

    /// <summary>400 for a route id that is not a plugin id (<see cref="PluginIds"/>): it never reaches a plugin directory.</summary>
    private static IResult InvalidPluginId(string id) =>
        Results.Json(new ApiError(ErrorCode.InvalidInput, PluginIds.Problem(id.Trim().ToLowerInvariant()) ?? "Not a plugin id."), statusCode: StatusCodes.Status400BadRequest);

    private static IResult Result(PluginOperationResult result)
    {
        int status = result.Success ? StatusCodes.Status200OK : result.ErrorCode switch
        {
            ErrorCode.PluginNotFound => StatusCodes.Status404NotFound,
            ErrorCode.PluginExecutionDenied => StatusCodes.Status403Forbidden,
            ErrorCode.InternalError => StatusCodes.Status500InternalServerError,
            _ => StatusCodes.Status400BadRequest
        };
        return Results.Json(new
        {
            success = result.Success,
            message = result.Message,
            errorCode = result.Success ? null : result.ErrorCode.ToString(),
            status = result.Status,
            data = result.Data
        }, JsonOptions, statusCode: status);
    }
}
