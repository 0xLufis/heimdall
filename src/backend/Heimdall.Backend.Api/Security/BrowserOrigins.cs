namespace Heimdall.Backend.Api.Security;

using Heimdall.Contracts.Configuration;

/// <summary>
/// The browser origins other than the backend's own that may call it with credentials: the one list behind the CORS
/// policy (<c>HeimdallCorsPolicy</c>) and the cross-site request guard (<see cref="CrossSiteRequestGuard"/>).
/// <list type="bullet">
/// <item>Dev builds with dev features on (and the Test environment): the local dev servers (<see cref="DevOrigins"/>),
/// e.g. Nuxt on :3000 calling the backend on :5099.</item>
/// <item>Otherwise <c>ALLOWED_ORIGINS</c> (comma or semicolon separated); none by default, which is right for a web
/// app served from the same origin as <c>/api/v1</c> through the reverse proxy.</item>
/// </list>
/// </summary>
public sealed class BrowserOrigins
{
    /// <summary>Configuration key of the production list.</summary>
    public const string AllowedOriginsKey = "ALLOWED_ORIGINS";

    /// <summary>The local dev servers' origins (Nuxt, Vite, Swagger UI on the backend itself).</summary>
    public static readonly IReadOnlyList<string> DevOrigins = new[]
    {
        "http://localhost:3000",
        "http://127.0.0.1:3000",
        "http://localhost:5099",
        "http://127.0.0.1:5099",
        "http://localhost:5173",
        "http://127.0.0.1:5173",
    };

    public BrowserOrigins(IReadOnlyList<string> origins, bool isDevelopmentList)
    {
        Origins = origins;
        IsDevelopmentList = isDevelopmentList;
    }

    /// <summary>The allowed origins as configured (for CORS).</summary>
    public IReadOnlyList<string> Origins { get; }

    /// <summary>True when <see cref="Origins"/> is the dev servers' list.</summary>
    public bool IsDevelopmentList { get; }

    /// <summary>Resolves the list for this process.</summary>
    public static BrowserOrigins Resolve(IConfiguration configuration, BackendFeatureFlags featureFlags, IHostEnvironment environment)
    {
#if HEIMDALL_DEV
        if (featureFlags.EnableDevFeatures || environment.IsEnvironment(HostEnvironmentSecurityExtensions.TestEnvironmentName))
        {
            return new BrowserOrigins(DevOrigins, isDevelopmentList: true);
        }
#endif
        var configured = configuration[AllowedOriginsKey]
            ?.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            ?? Array.Empty<string>();
        return new BrowserOrigins(configured, isDevelopmentList: false);
    }

    /// <summary>True when <paramref name="origin"/> (scheme://host[:port]) is on the list (default ports and case ignored).</summary>
    public bool Allows(string origin) => Origins.Any(o => SameOrigin(o, origin));

    /// <summary>
    /// True when both strings name the same origin: scheme, host (case-insensitive) and port, a scheme's default
    /// port written or not. A value that is not an absolute http(s) URI never matches (also <c>"null"</c>).
    /// </summary>
    public static bool SameOrigin(string? a, string? b)
    {
        if (!TryParse(a, out var x) || !TryParse(b, out var y)) return false;
        return string.Equals(x.Scheme, y.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.IdnHost, y.IdnHost, StringComparison.OrdinalIgnoreCase)
            && x.Port == y.Port;
    }

    /// <summary>The origin (scheme://host[:port]) of an absolute http(s) URL such as a <c>Referer</c>, or null.</summary>
    public static string? OriginOf(string? url) =>
        TryParse(url, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;

    private static bool TryParse(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps) return false;
        uri = parsed;
        return true;
    }
}
