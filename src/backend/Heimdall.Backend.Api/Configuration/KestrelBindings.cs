using Microsoft.AspNetCore.Hosting;

namespace Heimdall.Backend.Api.Configuration;

/// <summary>One explicit Kestrel endpoint.</summary>
public sealed record KestrelEndpoint(int Port, bool Https);

/// <summary>
/// Which endpoints the backend listens on. Explicit <c>Listen</c> calls make Kestrel ignore
/// <c>ASPNETCORE_URLS</c> ("Overriding address(es) ..."), so the backend used to bind 5099 and HTTPS 7158
/// outside Development whatever the deployment asked for: <c>docker-compose.prod.yml</c> sets
/// <c>ASPNETCORE_URLS=http://+:5001</c> and maps 5001, where nothing listened, and the HTTPS endpoint failed
/// to start in a container without a certificate.
/// <list type="bullet">
///   <item>Development: 5099 and 5001 over HTTP on every interface, whatever is configured (launch profiles
///   bind localhost only; agents in the Windows VM and containers reach the host on 5001).</item>
///   <item>Otherwise, when URLs or Kestrel endpoints are configured (<c>ASPNETCORE_URLS</c>, <c>--urls</c>,
///   <c>Kestrel:Endpoints</c>): exactly those; no explicit endpoint is added.</item>
///   <item>Otherwise: 5099 over HTTP, plus HTTPS on 7158 when a default certificate is configured
///   (<c>Kestrel:Certificates:Default</c>).</item>
/// </list>
/// </summary>
public static class KestrelBindings
{
    public const int ApiPort = 5099;
    public const int DevelopmentAltPort = 5001;
    public const int HttpsPort = 7158;

    /// <summary>The explicit endpoints to add; empty = leave the binding to the configured URLs / endpoints.</summary>
    public static IReadOnlyList<KestrelEndpoint> Resolve(IConfiguration configuration, bool isDevelopment)
    {
        if (isDevelopment)
        {
            return new[] { new KestrelEndpoint(ApiPort, false), new KestrelEndpoint(DevelopmentAltPort, false) };
        }
        if (HasConfiguredAddresses(configuration)) return Array.Empty<KestrelEndpoint>();

        var endpoints = new List<KestrelEndpoint> { new(ApiPort, false) };
        if (HasDefaultCertificate(configuration)) endpoints.Add(new KestrelEndpoint(HttpsPort, true));
        return endpoints;
    }

    /// <summary><c>urls</c> (ASPNETCORE_URLS, --urls) or <c>Kestrel:Endpoints</c>. The base image's ASPNETCORE_HTTP_PORTS default does not count.</summary>
    public static bool HasConfiguredAddresses(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration[WebHostDefaults.ServerUrlsKey])
        || configuration.GetSection("Kestrel:Endpoints").GetChildren().Any();

    public static bool HasDefaultCertificate(IConfiguration configuration)
    {
        var certificate = configuration.GetSection("Kestrel:Certificates:Default");
        return !string.IsNullOrWhiteSpace(certificate["Path"]) || !string.IsNullOrWhiteSpace(certificate["Subject"]);
    }
}
