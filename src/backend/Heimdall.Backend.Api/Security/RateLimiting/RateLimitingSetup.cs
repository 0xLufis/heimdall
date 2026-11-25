using System.Globalization;
using System.Threading.RateLimiting;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;

namespace Heimdall.Backend.Api.Security.RateLimiting;

/// <summary>Names of the HTTP rate limit policies (<c>[EnableRateLimiting(...)]</c>).</summary>
public static class RateLimitPolicies
{
    /// <summary>Endpoints without a user session (<see cref="HeimdallRateLimitOptions.Anonymous"/>).</summary>
    public const string Anonymous = "anonymous";
    /// <summary>Credential and enrolment routes (<see cref="HeimdallRateLimitOptions.Auth"/>).</summary>
    public const string Auth = "auth";
    /// <summary>HTTP report endpoints (<see cref="HeimdallRateLimitOptions.Reports"/>; unidentified callers: the anonymous limit).</summary>
    public const string Reports = "reports";
    /// <summary>
    /// <c>pki/workstation-identity</c>: <see cref="HeimdallRateLimitOptions.WorkstationIdentity"/> for calls with the BFF
    /// service key, <see cref="HeimdallRateLimitOptions.Auth"/> for anyone else.
    /// </summary>
    public const string WorkstationIdentity = "workstation-identity";
}

public static class RateLimitingSetup
{
    /// <summary>Registers the options, the monitor, the reporter throttle and the per-caller HTTP policies.</summary>
    public static IServiceCollection AddHeimdallRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<HeimdallRateLimitOptions>(configuration.GetSection(HeimdallRateLimitOptions.SectionName));
        services.AddSingleton<RateLimitMonitor>();
        services.AddSingleton<ReporterThrottle>();
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            foreach (var policy in new[] { RateLimitPolicies.Anonymous, RateLimitPolicies.Auth, RateLimitPolicies.Reports, RateLimitPolicies.WorkstationIdentity })
            {
                limiter.AddPolicy(policy, http => Partition(http, policy));
            }
            limiter.OnRejected = async (context, cancellationToken) =>
            {
                var http = context.HttpContext;
                var options = http.RequestServices.GetRequiredService<IOptions<HeimdallRateLimitOptions>>().Value;
                var policy = http.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName ?? "http";
                var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var after) && after > TimeSpan.Zero
                    ? after
                    : TimeSpan.FromSeconds(Math.Max(1, options.Anonymous.WindowSeconds));
                http.RequestServices.GetRequiredService<RateLimitMonitor>()
                    .Rejected(policy, RateLimitCaller.Identify(http, options).Key ?? "bff");
                await WriteTooManyRequestsAsync(http.Response, retryAfter, cancellationToken);
            };
        });
        return services;
    }

    /// <summary>The bucket of a request under <paramref name="policy"/>: one fixed window per caller.</summary>
    public static RateLimitPartition<string> Partition(HttpContext http, string policy)
    {
        var options = http.RequestServices.GetRequiredService<IOptions<HeimdallRateLimitOptions>>().Value;
        if (!options.Enabled) return RateLimitPartition.GetNoLimiter("disabled");

        var caller = RateLimitCaller.Identify(http, options);
        if (caller.Key == null) return RateLimitPartition.GetNoLimiter("bff");

        var limit = policy switch
        {
            RateLimitPolicies.Auth => options.Auth,
            RateLimitPolicies.WorkstationIdentity => RateLimitCaller.HasValidServiceKey(http) ? options.WorkstationIdentity : options.Auth,
            RateLimitPolicies.Reports when !caller.Anonymous => options.Reports,
            _ => options.Anonymous
        };
        var (permits, window) = limit.Effective();
        return RateLimitPartition.GetFixedWindowLimiter(caller.Key, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = window,
            QueueLimit = 0,
            AutoReplenishment = true
        });
    }

    /// <summary>Whole seconds for <c>Retry-After</c>, at least one.</summary>
    public static string RetryAfterSeconds(TimeSpan retryAfter) =>
        Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    private static ApiError TooManyRequests(TimeSpan retryAfter) =>
        new(ErrorCode.RateLimited, $"Too many requests. Retry after {RetryAfterSeconds(retryAfter)} s.", null);

    private static async Task WriteTooManyRequestsAsync(HttpResponse response, TimeSpan retryAfter, CancellationToken cancellationToken)
    {
        if (response.HasStarted) return;
        response.StatusCode = StatusCodes.Status429TooManyRequests;
        response.Headers.RetryAfter = RetryAfterSeconds(retryAfter);
        await response.WriteAsJsonAsync(TooManyRequests(retryAfter), cancellationToken);
    }

    /// <summary>
    /// Counts a refused kiosk lookup (unknown workstation, invalid certificate, station not bound) against the client
    /// address the BFF forwarded and returns the 429 to answer with once that address is over
    /// <see cref="ReporterRateLimits.KioskStationMiss"/>; null otherwise. Not counted when no trusted proxy forwarded a
    /// client address (<see cref="RateLimitCaller.TryForwardedClientAddress"/>): the BFF's address would stand for every kiosk.
    /// </summary>
    public static ObjectResult? KioskMissLimitExceeded(this ControllerBase controller)
    {
        var http = controller.HttpContext;
        var options = http?.RequestServices?.GetService<IOptions<HeimdallRateLimitOptions>>()?.Value;
        if (options == null || !RateLimitCaller.TryForwardedClientAddress(http!, options, out var address)) return null;
        return controller.ReporterLimitExceeded(ReporterCategories.KioskStationMiss, address);
    }

    /// <summary>
    /// For an action whose reporter is only known after reading the request: takes a permit of
    /// <paramref name="reporter"/> and returns the 429 (with <c>Retry-After</c>) to answer with when it is over its
    /// limit, else null. Without a registered <see cref="ReporterThrottle"/> (controllers built by hand in tests)
    /// nothing is limited.
    /// </summary>
    public static ObjectResult? ReporterLimitExceeded(this ControllerBase controller, string category, string? reporter)
    {
        var throttle = controller.HttpContext?.RequestServices?.GetService<ReporterThrottle>();
        if (throttle == null || throttle.TryAcquire(category, reporter, out var retryAfter)) return null;
        controller.Response.Headers.RetryAfter = RetryAfterSeconds(retryAfter);
        return new ObjectResult(TooManyRequests(retryAfter)) { StatusCode = StatusCodes.Status429TooManyRequests };
    }
}
