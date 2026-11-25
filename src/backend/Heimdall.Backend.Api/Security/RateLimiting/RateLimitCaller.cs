using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Contracts.Security;

namespace Heimdall.Backend.Api.Security.RateLimiting;

public enum RateLimitCallerKind
{
    /// <summary>A signed-in user (session).</summary>
    User,
    /// <summary>An edge agent, PLC gateway or simulator that presented the agent key.</summary>
    Agent,
    /// <summary>A kiosk workstation the BFF forwards with its service key.</summary>
    Kiosk,
    /// <summary>
    /// The BFF with its service key, for a caller the request does not name and without a client address forwarded
    /// through a trusted proxy: not limited here.
    /// </summary>
    BffUnattributed,
    /// <summary>Nobody we know: the client address.</summary>
    Address
}

/// <summary>Who a request is counted against. <see cref="Key"/> is the bucket; null for <see cref="RateLimitCallerKind.BffUnattributed"/>.</summary>
public readonly record struct RateLimitCaller(RateLimitCallerKind Kind, string? Key)
{
    /// <summary>An unidentified caller: stricter limits apply and nothing it claims about itself is believed.</summary>
    public bool Anonymous => Kind == RateLimitCallerKind.Address;

    /// <summary>
    /// Machine credentials first (they never travel with a user session: the BFF strips them from user calls), then
    /// the signed-in user, then the address.
    /// <list type="bullet">
    /// <item>Valid agent key: the device named in <c>X-Heimdall-Machine-Identifier</c>, else the agent's address
    /// (agents call the backend directly). A claimed identifier is believed only with the key.</item>
    /// <item>Valid BFF service key: the kiosk the BFF forwards (its workstation certificate header, the
    /// <c>clientPcId</c> query value or the machine identifier header). When the request names none
    /// (<c>pki/workstation-identity</c> and kiosk tickets carry the workstation in the body), the caller is the
    /// client address the BFF forwarded in <c>X-Forwarded-For</c>, the same <c>ip:</c> bucket that address has
    /// without the BFF, provided the BFF's own address is a trusted proxy
    /// (<see cref="TryForwardedClientAddress"/>). Without a trusted forwarded address the call is not limited
    /// here: the BFF's address would be one bucket for every kiosk. Endpoints whose reporter is in the body limit
    /// it themselves (<see cref="ReporterThrottle"/>).</item>
    /// <item>A session: the user id. The anonymous development administrator is not a user (it is everyone
    /// without a session) and falls through to the address.</item>
    /// <item>Otherwise the client address (<see cref="ClientAddress"/>).</item>
    /// </list>
    /// </summary>
    public static RateLimitCaller Identify(HttpContext http, HeimdallRateLimitOptions options)
    {
        var services = http.RequestServices;
        var configuration = services?.GetService<IConfiguration>();
        var developmentOrTest = services?.GetService<IHostEnvironment>()?.IsDevelopmentOrTest() ?? false;
        var headers = http.Request.Headers;

        var agentKey = headers[AgentCredentials.HttpHeaderName].FirstOrDefault();
        if (!string.IsNullOrEmpty(agentKey) && AgentKeyPolicy.IsAccepted(configuration?[AgentCredentials.KeyEnvironmentVariable], agentKey, developmentOrTest))
        {
            var device = Clean(headers[AgentCredentials.MachineIdentifierHeaderName].FirstOrDefault());
            return new RateLimitCaller(RateLimitCallerKind.Agent, device != null ? $"agent:{device}" : $"agent-ip:{ClientAddress(http, options)}");
        }

        if (HasValidServiceKey(http))
        {
            var certificate = headers[WorkstationCertificateHeader].FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(certificate))
            {
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(certificate)), 0, 16).ToLowerInvariant();
                return new RateLimitCaller(RateLimitCallerKind.Kiosk, $"kiosk:cert:{digest}");
            }
            if (Guid.TryParse(http.Request.Query["clientPcId"].FirstOrDefault(), out var clientPcId))
            {
                return new RateLimitCaller(RateLimitCallerKind.Kiosk, $"kiosk:pc:{clientPcId:D}");
            }
            var device = Clean(headers[AgentCredentials.MachineIdentifierHeaderName].FirstOrDefault());
            if (device != null) return new RateLimitCaller(RateLimitCallerKind.Kiosk, $"kiosk:device:{device}");
            // No kiosk named: the client the BFF relays for, when the BFF is a trusted proxy and forwarded one.
            return TryForwardedClientAddress(http, options, out var forwardedClient)
                ? new RateLimitCaller(RateLimitCallerKind.Address, $"ip:{forwardedClient}")
                : new RateLimitCaller(RateLimitCallerKind.BffUnattributed, null);
        }

        var user = http.User;
        var userId = user?.Identity?.IsAuthenticated == true ? user.FindFirstValue(ClaimTypes.NameIdentifier) : null;
        if (!string.IsNullOrWhiteSpace(userId) && userId != AnonymousDevelopmentAdministratorId)
        {
            return new RateLimitCaller(RateLimitCallerKind.User, $"user:{userId}");
        }

        return new RateLimitCaller(RateLimitCallerKind.Address, $"ip:{ClientAddress(http, options)}");
    }

    /// <summary>True when the request carries the BFF service key this backend accepts (<see cref="BffServiceKey.Decide"/>).</summary>
    public static bool HasValidServiceKey(HttpContext http)
    {
        var services = http.RequestServices;
        var serviceKey = http.Request.Headers[BffServiceKey.HeaderName].FirstOrDefault();
        if (string.IsNullOrEmpty(serviceKey)) return false;
        var configuration = services?.GetService<IConfiguration>();
        var developmentOrTest = services?.GetService<IHostEnvironment>()?.IsDevelopmentOrTest() ?? false;
        return BffServiceKey.Decide(configuration?[BffServiceKey.EnvironmentVariable], serviceKey, developmentOrTest) == StatusCodes.Status200OK;
    }

    /// <summary>Header the BFF forwards a kiosk's certificate in (<c>TerminalStationController.CertificateHeader</c>).</summary>
    public const string WorkstationCertificateHeader = "X-Heimdall-Workstation-Certificate";

    /// <summary>Id of the principal dev builds give requests without a session (<c>DevAdministratorFallback.DevAdminUserId</c>).</summary>
    public const string AnonymousDevelopmentAdministratorId = "dev-admin-id";

    /// <summary>
    /// The client's address: the socket address, unless that is a configured trusted proxy
    /// (<see cref="HeimdallRateLimitOptions.TrustedProxies"/>), in which case the right-most
    /// <c>X-Forwarded-For</c> entry that is not itself a trusted proxy. IPv6 clients are counted per /64.
    /// </summary>
    public static string ClientAddress(HttpContext http, HeimdallRateLimitOptions options)
    {
        if (TryForwardedClientAddress(http, options, out var forwarded)) return forwarded;
        var remote = http.Connection.RemoteIpAddress;
        return remote == null ? "unknown" : Bucket(remote);
    }

    /// <summary>
    /// The client address a trusted proxy forwarded: true only when the socket address is a configured trusted proxy
    /// (<see cref="HeimdallRateLimitOptions.TrustedProxies"/>) and <c>X-Forwarded-For</c> has an entry that is not
    /// one (the right-most such entry; nothing left of a malformed entry is believed). False when no proxy is
    /// trusted, the request did not come through one, or it forwarded nothing usable: the caller then decides what
    /// the socket address means (a client, or the BFF standing for many).
    /// </summary>
    public static bool TryForwardedClientAddress(HttpContext http, HeimdallRateLimitOptions options, out string address)
    {
        address = string.Empty;
        var remote = http.Connection.RemoteIpAddress;
        if (remote == null || options.TrustedProxies.Count == 0 || !IsTrusted(remote, options.TrustedProxies)) return false;
        var forwarded = http.Request.Headers["X-Forwarded-For"].SelectMany(v => (v ?? string.Empty).Split(',')).Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
        for (var i = forwarded.Count - 1; i >= 0; i--)
        {
            if (!IPAddress.TryParse(forwarded[i], out var hop)) break; // malformed: believe nothing left of it
            if (IsTrusted(hop, options.TrustedProxies)) continue;
            address = Bucket(hop);
            return true;
        }
        return false;
    }

    private static string Bucket(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>
    /// True when <paramref name="http"/>'s peer (the socket address) is a configured trusted reverse proxy
    /// (<see cref="HeimdallRateLimitOptions.TrustedProxies"/>), whose forwarded headers may then be believed.
    /// Also used by <see cref="Heimdall.Backend.Api.Security.CrossSiteRequestGuard"/> for <c>X-Forwarded-Proto</c> /
    /// <c>X-Forwarded-Host</c>: one trust list for every forwarded header.
    /// </summary>
    public static bool FromTrustedProxy(HttpContext http, HeimdallRateLimitOptions options)
    {
        var remote = http.Connection.RemoteIpAddress;
        return remote != null && options.TrustedProxies.Count > 0 && IsTrusted(remote, options.TrustedProxies);
    }

    private static bool IsTrusted(IPAddress address, IEnumerable<string> proxies)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (var proxy in proxies)
        {
            if (string.IsNullOrWhiteSpace(proxy)) continue;
            if (proxy.Contains('/'))
            {
                if (IPNetwork.TryParse(proxy.Trim(), out var network) && network.Contains(address)) return true;
            }
            else if (IPAddress.TryParse(proxy.Trim(), out var single))
            {
                if (single.IsIPv4MappedToIPv6) single = single.MapToIPv4();
                if (single.Equals(address)) return true;
            }
        }
        return false;
    }

    /// <summary>A claimed identifier as a bucket name: trimmed, printable, at most 128 characters; null when empty.</summary>
    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = new string(value.Trim().Where(c => !char.IsControl(c)).Take(128).ToArray());
        return trimmed.Length == 0 ? null : trimmed;
    }
}
