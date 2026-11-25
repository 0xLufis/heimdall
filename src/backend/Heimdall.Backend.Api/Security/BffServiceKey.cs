namespace Heimdall.Backend.Api.Security;

using System.Security.Cryptography;
using System.Text;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

/// <summary>
/// Shared secret between the Nuxt BFF and the backend (<c>HEIMDALL_BFF_SERVICE_KEY</c>, header
/// <see cref="HeaderName"/>) for the machine-to-machine endpoints that serve callers without a user
/// session: kiosk workstation identity and workstation-authenticated tickets. Outside Development /
/// Test the key is required and, when unset, those endpoints answer 503 (fail closed); in
/// Development / Test an unset key lets callers through. Compared in constant time.
/// </summary>
public static class BffServiceKey
{
    public const string EnvironmentVariable = "HEIMDALL_BFF_SERVICE_KEY";
    public const string HeaderName = "X-Heimdall-Service-Key";
    /// <summary>Shortest key accepted as configured.</summary>
    public const int MinLength = 32;

    /// <summary>200: accepted, 401: wrong or missing key, 503: no (usable) key configured outside Development / Test.</summary>
    public static int Decide(string? configured, string? presented, bool isDevelopmentOrTest)
    {
        if (string.IsNullOrEmpty(configured) || configured.Length < MinLength)
        {
            return isDevelopmentOrTest ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
        }
        return !string.IsNullOrEmpty(presented)
               && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(configured), Encoding.UTF8.GetBytes(presented))
            ? StatusCodes.Status200OK
            : StatusCodes.Status401Unauthorized;
    }
}

/// <summary>Requires <see cref="BffServiceKey"/> on an action or controller (in addition to its own checks).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireBffServiceKeyAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var services = context.HttpContext.RequestServices;
        var configured = services.GetService<IConfiguration>()?[BffServiceKey.EnvironmentVariable];
        var environment = services.GetService<IHostEnvironment>();
        var presented = context.HttpContext.Request.Headers[BffServiceKey.HeaderName].FirstOrDefault();
        var status = BffServiceKey.Decide(configured, presented, environment?.IsDevelopmentOrTest() ?? false);
        if (status == StatusCodes.Status200OK) return;

        services.GetService<ILoggerFactory>()?.CreateLogger("BffServiceKey")
            .LogWarning("Refused {Path} from {Remote}: service key {Outcome}.", context.HttpContext.Request.Path,
                context.HttpContext.Connection.RemoteIpAddress, status == StatusCodes.Status503ServiceUnavailable ? "not configured" : "missing or wrong");
        context.Result = new ObjectResult(new ApiError(status == StatusCodes.Status503ServiceUnavailable ? ErrorCode.AccessDenied : ErrorCode.InvalidCredentials,
            status == StatusCodes.Status503ServiceUnavailable
                ? $"{BffServiceKey.EnvironmentVariable} is not configured."
                : $"{BffServiceKey.HeaderName} is missing or wrong."))
        { StatusCode = status };
    }
}
