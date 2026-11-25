namespace Heimdall.Agent.Daemon.LocalApi;

using System.Linq;
using System.Threading.Tasks;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Endpoint filter for local API routes that change state or expose diagnostics: the caller must
/// present the local API key in <see cref="LocalApiKey.HeaderName"/>. A custom header also keeps a
/// browser page on another origin from triggering these routes (no simple cross-site request can set it).
/// </summary>
public sealed class LocalApiKeyFilter : IEndpointFilter
{
    /// <inheritdoc />
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var key = http.RequestServices.GetRequiredService<ILocalApiKey>();
        string? presented = http.Request.Headers[LocalApiKey.HeaderName].FirstOrDefault();

        if (string.IsNullOrEmpty(presented))
        {
            return Results.Json(
                new ApiError(ErrorCode.AuthenticationRequired, $"{LocalApiKey.HeaderName} is required for this endpoint."),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        if (!key.Matches(presented))
        {
            http.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("LocalApi")
                .LogWarning("Local API call {Method} {Path} from {Remote} refused: invalid local API key.",
                    http.Request.Method, http.Request.Path, http.Connection.RemoteIpAddress);
            return Results.Json(
                new ApiError(ErrorCode.InvalidCredentials, "Invalid local API key."),
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return await next(context);
    }
}
