namespace Heimdall.Backend.Api.Security;

using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Errors;

/// <summary>
/// The platform module an endpoint belongs to (docs/MODULE_ARCHITECTURE.md section 4). Every controller and hub
/// carries one, on the class; an action may name another one, which then applies to it alone (the most specific
/// attribute wins). <see cref="PlatformModuleId.Core"/> marks an endpoint that is always available.
/// <c>PlatformModuleGateTests</c> fails for a controller or hub without one.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class PlatformModuleAttribute : Attribute
{
    public PlatformModuleAttribute(PlatformModuleId module, string? reason = null)
    {
        Module = module;
        Reason = reason;
    }

    /// <summary>The module whose switch decides whether the endpoint is served.</summary>
    public PlatformModuleId Module { get; }

    /// <summary>Why an action deviates from its controller's module (documentation; required by the tests then).</summary>
    public string? Reason { get; }
}

/// <summary>
/// Refuses every request to an endpoint of a disabled module with 503 <see cref="ErrorCode.ModuleDisabled"/>, the
/// status and message the web app's BFF answers for the same module (<c>server/utils/featureFlags.ts</c>,
/// <c>assertModuleEnabled</c>). Runs before authentication, like the BFF's <c>02.moduleGating.ts</c>, and for every
/// caller: browser sessions, the BFF, kiosks, automation keys, webhooks and agents. The module switches are read
/// once at start-up (<see cref="PlatformModuleFlags"/>). An endpoint without <see cref="PlatformModuleAttribute"/>
/// (the error page, dev-only Swagger redirects) is not gated; controllers and hubs always have one (tests).
/// </summary>
public sealed class ModuleGateMiddleware
{
    private readonly RequestDelegate _next;
    private readonly PlatformModuleFlags _modules;
    private readonly ILogger<ModuleGateMiddleware> _logger;

    public ModuleGateMiddleware(RequestDelegate next, PlatformModuleFlags modules, ILogger<ModuleGateMiddleware> logger)
    {
        _next = next;
        _modules = modules;
        _logger = logger;
    }

    public Task InvokeAsync(HttpContext context)
    {
        var module = ModuleOf(context.GetEndpoint());
        if (module is { } owner && !_modules.IsEnabled(owner))
        {
            _logger.LogDebug("Refused {Method} {Path}: module {Module} is disabled.", context.Request.Method, context.Request.Path, PlatformModuleFlags.Name(owner));
            return WriteDisabledAsync(context.Response, owner, context.RequestAborted);
        }
        return _next(context);
    }

    /// <summary>The module an endpoint belongs to (the most specific <see cref="PlatformModuleAttribute"/>), or null.</summary>
    public static PlatformModuleId? ModuleOf(Endpoint? endpoint) =>
        endpoint?.Metadata.GetMetadata<PlatformModuleAttribute>()?.Module;

    /// <summary>The BFF's wording for a disabled module.</summary>
    public static string DisabledMessage(PlatformModuleId module) =>
        $"Service Unavailable: Module '{PlatformModuleFlags.Name(module)}' is currently disabled on this instance.";

    private static async Task WriteDisabledAsync(HttpResponse response, PlatformModuleId module, CancellationToken cancellationToken)
    {
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await response.WriteAsJsonAsync(new ApiError(ErrorCode.ModuleDisabled, DisabledMessage(module), PlatformModuleFlags.Name(module)), cancellationToken);
    }
}
