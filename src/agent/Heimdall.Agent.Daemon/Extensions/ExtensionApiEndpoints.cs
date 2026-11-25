namespace Heimdall.Agent.Daemon.Extensions;

using System;
using System.Net;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Extensions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

public class ExtensionAuthFilter : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var configService = context.HttpContext.RequestServices.GetRequiredService<IConfigurationService>();
        var config = configService.Config;

        // 1. Loopback restriction check
        if (config.RequireLoopbackForExtensions)
        {
            var remoteIp = context.HttpContext.Connection.RemoteIpAddress;
            if (remoteIp != null && !IPAddress.IsLoopback(remoteIp))
            {
                return Results.Json(
                    new ApiError(ErrorCode.AccessDenied, "Extension API is restricted to loopback callers."),
                    statusCode: StatusCodes.Status403Forbidden);
            }
        }

        // 2. Authentication: every caller presents the key, loopback ones too (review sweep-03). There always is one:
        // ExtensionApiKey in agent.json, HEIMDALL_EXTENSION_KEY, or the key the agent generated on its first start
        // (<state>/extension-api.key), which plugins with 'localapi' receive as HEIMDALL_EXTENSION_KEY.
        string? providedKey = context.HttpContext.Request.Headers["X-Extension-Key"].FirstOrDefault();
        if (string.IsNullOrEmpty(providedKey))
        {
            var authHeader = context.HttpContext.Request.Headers["Authorization"].FirstOrDefault();
            if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                providedKey = authHeader.Substring("Bearer ".Length).Trim();
            }
        }

        if (string.IsNullOrEmpty(providedKey))
        {
            return Results.Json(
                new ApiError(ErrorCode.AuthenticationRequired, "X-Extension-Key or Bearer token is required."),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        var key = context.HttpContext.RequestServices.GetRequiredService<IExtensionApiKey>();
        if (!key.Matches(config, providedKey))
        {
            return Results.Json(
                new ApiError(ErrorCode.InvalidCredentials, "Invalid Extension API key."),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return await next(context);
    }
}

public static class ExtensionApiEndpoints
{
    public static IEndpointRouteBuilder MapExtensionApi(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1");

        // --- Status & Diagnostics ---
        group.MapGet("/agent/status", (
            ISystemInfoService sysInfoService,
            IConfigurationService configService,
            IExtensionRegistry extensionRegistry,
            IPluginManager pluginManager,
            IMqttAgentClient mqtt,
            ISystemInfoReporter reporter) =>
        {
            var info = sysInfoService.GetSystemInfo();
            var config = configService.Config;

            string agentVersion = Environment.GetEnvironmentVariable("HEIMDALL_AGENT_VERSION")
                ?? typeof(ExtensionApiEndpoints).Assembly.GetName().Version?.ToString(3)
                ?? "1.0.0";

            var status = new AgentStatus
            {
                Hostname = info.Hostname,
                MachineIdentifier = info.MachineIdentifier,
                MacAddress = info.MacAddress,
                AgentVersion = agentVersion,
                BackendUrl = config.BackendUrl,
                AuthType = config.AuthType,
                // Review plugins-11: these were "true" and the time of the request, whatever the connection was.
                BackendConnected = mqtt.IsConnected,
                LastReportTimeUtc = reporter.LastReportDeliveredUtc,
                ActiveExtensionsCount = extensionRegistry.GetActiveComponents().Count,
                ActivePluginsCount = pluginManager.GetInstalledPlugins().Count,
                Environment = config.Environment
            };

            return Results.Ok(status);
        });

        // --- Custom Component Ingestion ---
        group.MapPost("/extensions/components", async (
            CustomComponentSubmission submission,
            IExtensionRegistry registry,
            ISystemInfoReporter reporter,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("ExtensionApi");
            if (submission == null)
            {
                logger.LogWarning("Rejecting null extension component submission payload.");
                return Results.BadRequest(new ApiError(ErrorCode.InvalidInput, "Submission payload cannot be null."));
            }

            bool success = registry.RegisterOrUpdateComponent(submission, out var error);
            if (!success)
            {
                logger.LogWarning("Extension component registration rejected for '{Name}': {Error}", submission.ComponentName, error);
                return Results.BadRequest(new ApiError(ErrorCode.InvalidPayload, error ?? "Component registration failed"));
            }

            if (submission.ImmediateSync)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await reporter.TriggerSyncAsync();
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed executing background immediate telemetry sync pass.");
                    }
                });
            }

            return Results.Ok(new { Message = $"Component '{submission.ComponentName}' registered successfully." });
        }).AddEndpointFilter<ExtensionAuthFilter>();

        group.MapGet("/extensions/components", (IExtensionRegistry registry) =>
        {
            return Results.Ok(registry.GetActiveComponents());
        }).AddEndpointFilter<ExtensionAuthFilter>();

        group.MapDelete("/extensions/components/{name}", (string name, IExtensionRegistry registry) =>
        {
            bool removed = registry.RemoveComponent(name);
            if (!removed)
            {
                return Results.NotFound(new ApiError(ErrorCode.EntityNotFound, $"Component '{name}' was not found."));
            }
            return Results.NoContent();
        }).AddEndpointFilter<ExtensionAuthFilter>();

        // --- Custom Telemetry Ingestion ---
        // Queued (bounded, oldest dropped first) and forwarded to the backend by ExtensionForwarder on the device's
        // MQTT telemetry topic; the body is limited to ExtensionPayloadMaxBytes.
        group.MapPost("/extensions/telemetry", async (HttpContext http, IExtensionRegistry registry, IConfigurationService configService) =>
        {
            var (telemetry, refused) = await ReadBoundedJsonAsync<CustomTelemetrySubmission>(http, configService.Config.ExtensionPayloadMaxBytes);
            if (refused != null) return refused;
            if (!registry.EnqueueTelemetry(telemetry!, out var error))
            {
                return Results.BadRequest(new ApiError(ErrorCode.InvalidInput, error ?? "Invalid telemetry submission."));
            }
            return Results.Accepted(value: new { Queued = telemetry!.Metrics.Count, Status = "Queued for forwarding to the backend" });
        }).AddEndpointFilter<ExtensionAuthFilter>();

        // --- Custom Event Ingestion ---
        group.MapPost("/extensions/events", async (HttpContext http, IExtensionRegistry registry, IConfigurationService configService) =>
        {
            var (customEvent, refused) = await ReadBoundedJsonAsync<CustomEventSubmission>(http, configService.Config.ExtensionPayloadMaxBytes);
            if (refused != null) return refused;
            if (!registry.EnqueueEvent(customEvent!, out var error))
            {
                return Results.BadRequest(new ApiError(ErrorCode.InvalidInput, error ?? "Invalid event."));
            }
            return Results.Accepted(value: new { Queued = 1, Status = "Queued for forwarding to the backend" });
        }).AddEndpointFilter<ExtensionAuthFilter>();

        // --- Immediate Sync Trigger ---
        group.MapPost("/agent/sync", async (ISystemInfoReporter reporter) =>
        {
            var res = await reporter.TriggerSyncAsync();
            return Results.Ok(new { Success = res?.Success ?? false, Message = res?.Message ?? "Sync completed" });
        }).AddEndpointFilter<ExtensionAuthFilter>();

        // --- Plugins Query ---
        group.MapGet("/plugins", (IPluginManager pluginManager) =>
        {
            return Results.Ok(pluginManager.GetInstalledPlugins());
        }).AddEndpointFilter<ExtensionAuthFilter>();

        group.MapGet("/agent/plugins", (IPluginManager pluginManager) =>
        {
            return Results.Ok(pluginManager.GetInstalledPlugins());
        }).AddEndpointFilter<ExtensionAuthFilter>();

        return app;
    }

    private static readonly System.Text.Json.JsonSerializerOptions BodyOptions = new(System.Text.Json.JsonSerializerDefaults.Web);

    /// <summary>
    /// Reads at most <paramref name="maxBytes"/> of the body and deserializes it: 413 beyond the limit (the rest is not
    /// read), 400 for a body that is not the expected JSON object.
    /// </summary>
    internal static async Task<(T? Value, IResult? Refused)> ReadBoundedJsonAsync<T>(HttpContext http, int maxBytes) where T : class
    {
        int limit = Math.Max(1, maxBytes);
        if (http.Request.ContentLength is long declared && declared > limit) return (null, TooLarge(limit));
        using var buffer = new System.IO.MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await http.Request.Body.ReadAsync(chunk, http.RequestAborted)) > 0)
        {
            if (buffer.Length + read > limit) return (null, TooLarge(limit));
            await buffer.WriteAsync(chunk.AsMemory(0, read), http.RequestAborted);
        }
        try
        {
            var value = buffer.Length == 0 ? null : System.Text.Json.JsonSerializer.Deserialize<T>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), BodyOptions);
            return value == null
                ? (null, Results.BadRequest(new ApiError(ErrorCode.InvalidPayload, "The body must be a JSON object.")))
                : (value, null);
        }
        catch (System.Text.Json.JsonException ex)
        {
            return (null, Results.BadRequest(new ApiError(ErrorCode.InvalidPayload, $"The body is not valid JSON for this endpoint: {ex.Message}")));
        }

        static IResult TooLarge(int limit) => Results.Json(
            new ApiError(ErrorCode.InvalidPayload, $"The body is larger than {limit} bytes (ExtensionPayloadMaxBytes)."),
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }
}
