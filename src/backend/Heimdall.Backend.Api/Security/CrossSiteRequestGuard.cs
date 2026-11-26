namespace Heimdall.Backend.Api.Security;

using System.Security.Claims;
using Heimdall.Backend.Api.Security.RateLimiting;
using Heimdall.Contracts.Errors;
using Microsoft.Extensions.Options;

/// <summary>
/// CSRF and cross-site WebSocket hijacking protection for requests a browser authenticates on its own: the
/// Better-Auth session cookie (sent with every request to this host, whichever page made it) and, in dev builds, the
/// anonymous dev administrator (<see cref="DevAdministratorFallback"/>: any request without credentials).
/// <para>
/// <b>Which requests.</b> Unsafe methods (anything but GET, HEAD, OPTIONS, TRACE) on every endpoint, and every
/// request to <c>/hubs/*</c> (the SignalR WebSocket upgrade and the SSE / long-polling transports are GETs that carry
/// the cookie). Which credential applies is decided from the authentication result (<see cref="Classify"/>), not from
/// the headers alone: a request authenticated by a bearer token (the BFF) or left to an endpoint's own key scheme
/// (automation keys) is exempt, because a page cannot add <c>Authorization</c>, <c>X-Api-Key</c> or
/// <c>X-Extension-Key</c> to a cross-origin request without a CORS preflight, which only <see cref="BrowserOrigins"/>
/// pass. So is a request with neither the cookie nor the dev administrator (agent key, BFF service key, webhook
/// signatures, anonymous callers). Such a header does not exempt a request that the session cookie or the dev
/// administrator authenticated: a same-origin page (DNS rebinding) may set any header it likes.
/// </para>
/// <para>
/// <b>Rule.</b> Accepted when <c>Sec-Fetch-Site</c> is <c>same-origin</c>, or when <c>Origin</c> (without one, the
/// origin of <c>Referer</c>) is the backend's own origin or on <see cref="BrowserOrigins"/>. The own origin is the
/// request's scheme and <c>Host</c>, or <c>X-Forwarded-Proto</c> / <c>X-Forwarded-Host</c> when the peer is a trusted
/// reverse proxy (<c>RateLimiting:TrustedProxies</c>, the same list the rate limiter trusts <c>X-Forwarded-For</c>
/// from). <c>Sec-Fetch-Site: none</c> (a request the user started outside any page) is not accepted by itself: no
/// legitimate unsafe call to the API is made that way. Everything else is refused with 403
/// <see cref="ErrorCode.CrossSiteRequestRejected"/>, including a cookie-authenticated unsafe request with none of
/// these headers (fail closed: every current browser sends <c>Origin</c> on a POST, and the BFF sends a bearer
/// token, not the cookie).
/// </para>
/// <para>
/// <b>Dev administrator.</b> A browser request that would run as the dev administrator is accepted only when its
/// <c>Origin</c> (else <c>Referer</c>) is on <see cref="BrowserOrigins"/> (the dev servers, Swagger UI on the backend
/// itself): same-origin and own-origin are not enough there, because DNS rebinding makes a hostile page "same origin"
/// with a backend that needs no credential.
/// </para>
/// <para>
/// <b>Requests without browser headers.</b> For the dev administrator, and for hub GETs, a request with no
/// <c>Sec-Fetch-Site</c>, <c>Origin</c> or <c>Referer</c> at all is accepted: only a non-browser client (curl, a test,
/// the .NET SignalR client) sends none, and such a client holds its credentials itself rather than borrowing a
/// victim's. A cookie-authenticated unsafe request without them is refused.
/// </para>
/// Runs after authentication (it needs to know whether the dev administrator applies) and before authorization.
/// </summary>
public sealed class CrossSiteRequestGuard
{
    /// <summary>The request header browsers set to how the requesting page relates to the target (Fetch Metadata).</summary>
    public const string SecFetchSiteHeader = "Sec-Fetch-Site";

    private readonly RequestDelegate _next;
    private readonly BrowserOrigins _origins;
    private readonly IOptionsMonitor<HeimdallRateLimitOptions> _proxyTrust;
    private readonly ILogger<CrossSiteRequestGuard> _logger;

    public CrossSiteRequestGuard(RequestDelegate next, BrowserOrigins origins, IOptionsMonitor<HeimdallRateLimitOptions> proxyTrust, ILogger<CrossSiteRequestGuard> logger)
    {
        _next = next;
        _origins = origins;
        _proxyTrust = proxyTrust;
        _logger = logger;
    }

    /// <summary>How the request is authenticated, as far as cross-site requests are concerned.</summary>
    public enum AmbientCredential
    {
        /// <summary>No credential a browser adds by itself: not guarded.</summary>
        None,

        /// <summary>The Better-Auth session cookie.</summary>
        SessionCookie,

        /// <summary>No credentials at all, run as the dev builds' anonymous dev administrator.</summary>
        DevAdministrator,
    }

    public Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        var hub = request.Path.StartsWithSegments("/hubs", StringComparison.OrdinalIgnoreCase);
        if (!hub && !IsUnsafe(request.Method)) return _next(context);

        var credential = Classify(request, context.User);
        if (credential == AmbientCredential.None) return _next(context);

        var refusal = Decide(context, credential, unsafeMethod: IsUnsafe(request.Method));
        if (refusal == null) return _next(context);

        _logger.LogWarning("Refused cross-site {Method} {Path} ({Credential}): {Reason}", request.Method, request.Path, credential, refusal);
        return WriteRefusalAsync(context.Response, refusal, context.RequestAborted);
    }

    /// <summary>True for methods that may change state (anything but GET, HEAD, OPTIONS, TRACE).</summary>
    public static bool IsUnsafe(string method) =>
        !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method));

    /// <summary>
    /// Which ambient credential the request relies on, judged by the principal authentication produced (the default
    /// scheme, <see cref="BetterAuthHandler"/>, has run), not by which headers are present.
    /// <list type="number">
    /// <item>The dev administrator, whatever the request carries: <see cref="BetterAuthHandler"/> falls back to it
    /// when a presented credential (a non-bearer <c>Authorization</c>, an unknown token or cookie, a non-<c>hmd_</c>
    /// <c>X-Api-Key</c>) does not resolve, so a credential header proves nothing about who the request runs as.</item>
    /// <item>A signed-in session: the handler reads the session cookie before <c>Authorization</c> and the
    /// <c>access_token</c> query parameter, so with the cookie present the cookie authenticated the request, and an
    /// added <c>Authorization</c>, <c>X-Api-Key</c> or <c>X-Extension-Key</c> does not exempt it. Without the cookie
    /// the session came from a bearer token or <c>access_token</c>, which a page cannot attach on its own.</item>
    /// <item>Not authenticated by the default scheme: an explicit credential header is left to the endpoint's own
    /// scheme (a database automation key, <c>AutomationApiKeyHandler</c>) and exempt; a session cookie that did not
    /// resolve is still treated as a cookie request (fail closed).</item>
    /// </list>
    /// </summary>
    public static AmbientCredential Classify(HttpRequest request, ClaimsPrincipal? user)
    {
        var authenticated = user?.Identity?.IsAuthenticated == true;
        if (authenticated && user!.FindFirst(ClaimTypes.NameIdentifier)?.Value == RateLimitCaller.AnonymousDevelopmentAdministratorId)
        {
            return AmbientCredential.DevAdministrator;
        }

        var cookie = !string.IsNullOrWhiteSpace(request.Cookies[BetterAuthHandler.SessionCookieName])
            || !string.IsNullOrWhiteSpace(request.Cookies[BetterAuthHandler.SecureSessionCookieName]);
        if (authenticated) return cookie ? AmbientCredential.SessionCookie : AmbientCredential.None;

        if (HasValue(request.Headers.Authorization) || HasValue(request.Headers["X-Api-Key"]) || HasValue(request.Headers["X-Extension-Key"]))
        {
            return AmbientCredential.None;
        }
        return cookie ? AmbientCredential.SessionCookie : AmbientCredential.None;
    }

    /// <summary>Null when the request may proceed, otherwise why it is refused.</summary>
    public string? Decide(HttpContext context, AmbientCredential credential, bool unsafeMethod)
    {
        var request = context.Request;
        var fetchSite = request.Headers[SecFetchSiteHeader].ToString().Trim();
        var originHeader = request.Headers.Origin.ToString().Trim();
        var referer = request.Headers.Referer.ToString().Trim();

        var noBrowserHeaders = fetchSite.Length == 0 && originHeader.Length == 0 && referer.Length == 0;
        if (noBrowserHeaders && (credential == AmbientCredential.DevAdministrator || !unsafeMethod)) return null;

        // SECURITY: the dev administrator needs no credential, so DNS rebinding (a page of evil.example whose name now
        // resolves to the developer's machine) would make "same origin" and "own origin" true for it: Sec-Fetch-Site,
        // Origin and Host all say evil.example. A browser request runs as the dev administrator only from a listed
        // origin (the dev servers). A cookie is bound to its host name, so cookie requests keep the own-origin rule.
        if (credential == AmbientCredential.DevAdministrator)
        {
            var browserOrigin = originHeader.Length > 0 ? originHeader : BrowserOrigins.OriginOf(referer);
            return browserOrigin != null && _origins.Allows(browserOrigin)
                ? null
                : $"the anonymous dev administrator is served to browsers only from the allowed origins, not {Printable(browserOrigin ?? "(none)")}";
        }

        if (string.Equals(fetchSite, "same-origin", StringComparison.OrdinalIgnoreCase)) return null;

        string? origin = originHeader.Length > 0 ? originHeader : BrowserOrigins.OriginOf(referer);
        if (string.IsNullOrEmpty(origin))
        {
            return referer.Length > 0
                ? "the Referer is not an http(s) URL and there is no Origin"
                : "no Origin, Referer or Sec-Fetch-Site: same-origin header";
        }

        var own = OwnOrigin(context);
        if (BrowserOrigins.SameOrigin(origin, own) || _origins.Allows(origin)) return null;
        return $"origin {Printable(origin)} is neither this server's ({own}) nor an allowed origin";
    }

    /// <summary>
    /// This backend's origin as the browser addressed it: the request's scheme and <c>Host</c>, or the right-most
    /// <c>X-Forwarded-Proto</c> / <c>X-Forwarded-Host</c> values when the peer is a trusted reverse proxy (the values
    /// the proxy nearest to us set; it must overwrite, not append, what the client sent).
    /// </summary>
    public string OwnOrigin(HttpContext context)
    {
        var request = context.Request;
        var scheme = request.Scheme;
        var host = request.Host.Value ?? string.Empty;
        if (RateLimitCaller.FromTrustedProxy(context, _proxyTrust.CurrentValue))
        {
            scheme = LastValue(request.Headers["X-Forwarded-Proto"]) ?? scheme;
            host = LastValue(request.Headers["X-Forwarded-Host"]) ?? host;
        }
        return $"{scheme}://{host}";
    }

    private static string? LastValue(Microsoft.Extensions.Primitives.StringValues values)
    {
        var last = values.SelectMany(v => (v ?? string.Empty).Split(',')).Select(v => v.Trim()).LastOrDefault(v => v.Length > 0);
        return string.IsNullOrEmpty(last) ? null : last;
    }

    private static bool HasValue(Microsoft.Extensions.Primitives.StringValues values) =>
        values.Any(v => !string.IsNullOrWhiteSpace(v));

    private static string Printable(string value) =>
        new(value.Where(c => !char.IsControl(c)).Take(200).ToArray());

    private static async Task WriteRefusalAsync(HttpResponse response, string reason, CancellationToken cancellationToken)
    {
        response.StatusCode = StatusCodes.Status403Forbidden;
        await response.WriteAsJsonAsync(new ApiError(ErrorCode.CrossSiteRequestRejected,
            ApiError.GetDefaultMessage(ErrorCode.CrossSiteRequestRejected), reason), cancellationToken);
    }
}
