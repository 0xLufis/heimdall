namespace Heimdall.Backend.Api.Security;

using Heimdall.Contracts.Security;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

/// <summary>Who may call a machine-to-machine endpoint, as decided by <see cref="MachineCallerKeys.Decide"/>.</summary>
public enum MachineCallerDecision
{
    /// <summary>A valid <c>HEIMDALL_AGENT_KEY</c> (or the Development / Test agent bypass).</summary>
    Agent,
    /// <summary>A valid <c>HEIMDALL_BFF_SERVICE_KEY</c> (or the Development / Test bypass for an unset key).</summary>
    BffService,
    /// <summary>A key was presented and is wrong, or none was presented outside Development / Test.</summary>
    Unauthorized,
    /// <summary>Outside Development / Test neither key is configured: nobody can call (fail closed).</summary>
    NotConfigured,
    /// <summary>Development / Test only: no key header at all (the agent policy's bypass); acts like the BFF.</summary>
    DevelopmentBypass
}

/// <summary>
/// Combines <see cref="AgentKeyPolicy"/> and <see cref="BffServiceKey"/> for endpoints that a machine
/// (edge agent, PLC gateway, fleet simulator) or the BFF on behalf of a kiosk may call without a user session.
/// The header that is presented decides which secret is checked, so a wrong key never falls through to the
/// other one; with no header only the Development / Test bypass of the agent policy applies.
/// </summary>
public static class MachineCallerKeys
{
    /// <summary><c>HttpContext.Items</c> key holding the <see cref="MachineCallerDecision"/> of an admitted call.</summary>
    public const string DecisionItemKey = "heimdall.machineCaller";

    /// <summary>The decision <see cref="RequireAgentOrBffServiceKeyAttribute"/> admitted the request with, if any.</summary>
    public static MachineCallerDecision? Of(HttpContext? http) =>
        http?.Items.TryGetValue(DecisionItemKey, out var value) == true && value is MachineCallerDecision decision ? decision : null;

    /// <summary>Decides the caller kind from the configured and presented secrets.</summary>
    public static MachineCallerDecision Decide(
        string? configuredAgentKey, string? presentedAgentKey,
        string? configuredServiceKey, string? presentedServiceKey,
        bool isDevelopmentOrTest)
    {
        if (!string.IsNullOrEmpty(presentedAgentKey))
        {
            return AgentKeyPolicy.IsAccepted(configuredAgentKey, presentedAgentKey, isDevelopmentOrTest)
                ? MachineCallerDecision.Agent
                : NotConfiguredOr(configuredAgentKey, configuredServiceKey, isDevelopmentOrTest);
        }

        if (!string.IsNullOrEmpty(presentedServiceKey))
        {
            return BffServiceKey.Decide(configuredServiceKey, presentedServiceKey, isDevelopmentOrTest) == StatusCodes.Status200OK
                ? MachineCallerDecision.BffService
                : NotConfiguredOr(configuredAgentKey, configuredServiceKey, isDevelopmentOrTest);
        }

        return AgentKeyPolicy.Decide(configuredAgentKey, null, isDevelopmentOrTest) == AgentKeyDecision.AcceptedDevelopmentBypass
            ? MachineCallerDecision.DevelopmentBypass
            : NotConfiguredOr(configuredAgentKey, configuredServiceKey, isDevelopmentOrTest);
    }

    private static MachineCallerDecision NotConfiguredOr(string? configuredAgentKey, string? configuredServiceKey, bool isDevelopmentOrTest)
        => !isDevelopmentOrTest
           && string.IsNullOrEmpty(configuredAgentKey)
           && (string.IsNullOrEmpty(configuredServiceKey) || configuredServiceKey.Length < BffServiceKey.MinLength)
            ? MachineCallerDecision.NotConfigured
            : MachineCallerDecision.Unauthorized;
}

/// <summary>
/// Requires the agent key (<see cref="AgentCredentials.HttpHeaderName"/>) or the BFF service key
/// (<see cref="BffServiceKey.HeaderName"/>) on an <c>[AllowAnonymous]</c> machine endpoint. Answers 401
/// for a wrong or missing key and 503 when neither secret is configured outside Development / Test.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireAgentOrBffServiceKeyAttribute : Attribute, IAuthorizationFilter
{
    public void OnAuthorization(AuthorizationFilterContext context)
    {
        var http = context.HttpContext;
        var services = http.RequestServices;
        var configuration = services.GetService<IConfiguration>();
        var environment = services.GetService<IHostEnvironment>();
        var decision = MachineCallerKeys.Decide(
            configuration?[AgentCredentials.KeyEnvironmentVariable],
            http.Request.Headers[AgentCredentials.HttpHeaderName].FirstOrDefault(),
            configuration?[BffServiceKey.EnvironmentVariable],
            http.Request.Headers[BffServiceKey.HeaderName].FirstOrDefault(),
            environment?.IsDevelopmentOrTest() ?? false);
        if (decision is MachineCallerDecision.Agent or MachineCallerDecision.BffService or MachineCallerDecision.DevelopmentBypass)
        {
            http.Items[MachineCallerKeys.DecisionItemKey] = decision;
            return;
        }

        services.GetService<ILoggerFactory>()?.CreateLogger("MachineCallerKeys")
            .LogWarning("Refused {Path} from {Remote}: {Outcome}.", http.Request.Path, http.Connection.RemoteIpAddress,
                decision == MachineCallerDecision.NotConfigured ? "neither HEIMDALL_AGENT_KEY nor the BFF service key is configured" : "agent or service key missing or wrong");
        var notConfigured = decision == MachineCallerDecision.NotConfigured;
        context.Result = new ObjectResult(new ApiError(
            notConfigured ? ErrorCode.AccessDenied : ErrorCode.InvalidAgentKey,
            notConfigured
                ? $"{AgentCredentials.KeyEnvironmentVariable} is not configured."
                : $"A valid {AgentCredentials.HttpHeaderName} or {BffServiceKey.HeaderName} is required."))
        {
            StatusCode = notConfigured ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status401Unauthorized
        };
    }
}
