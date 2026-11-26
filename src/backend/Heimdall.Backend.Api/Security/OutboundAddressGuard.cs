using System.Net;
using System.Net.Sockets;

namespace Heimdall.Backend.Api.Security;

/// <summary>
/// Which addresses the backend may open an outbound connection to on behalf of an administrator-supplied URL (task
/// tracker connections). Without it a tenant administrator points a connection at the backend itself, the cloud
/// metadata service or the compose network (Redis, PostgreSQL) and reads the answers back (review r9 A-3).
/// <list type="bullet">
/// <item>Never: loopback, unspecified (<c>0.0.0.0/8</c>, <c>::</c>), link-local (<c>169.254.0.0/16</c>, the metadata
/// service, <c>fe80::/10</c>), multicast, broadcast and the reserved <c>240.0.0.0/4</c>.</item>
/// <item>Only when listed in <c>TaskTrackers:AllowedPrivateNetworks</c> (CIDR list, empty by default): private and
/// shared ranges (<c>10/8</c>, <c>172.16/12</c>, <c>192.168/16</c>, <c>100.64/10</c>, IPv6 unique-local
/// <c>fc00::/7</c>), e.g. an on-premise Jira.</item>
/// <item>Everything else (public addresses).</item>
/// </list>
/// Also never: the IETF special-purpose ranges that are no ordinary internet host (review r10 B-6):
/// <c>192.0.0.0/24</c> (protocol assignments), <c>192.88.99.0/24</c> (6to4 relay anycast), the documentation ranges
/// <c>192.0.2.0/24</c>, <c>198.51.100.0/24</c>, <c>203.0.113.0/24</c> and <c>2001:db8::/32</c>, the discard prefix
/// <c>100::/64</c>, Teredo <c>2001::/32</c> (the IPv4 target is hidden in the address) and ORCHID
/// <c>2001:10::/28</c>, <c>2001:20::/28</c>. Opt-in like the private ranges: benchmarking <c>198.18.0.0/15</c> and
/// <c>2001:2::/48</c> (often lab networks), deprecated site-local <c>fec0::/10</c> and local-use NAT64
/// <c>64:ff9b:1::/48</c>.
/// IPv6 addresses that carry an IPv4 address are judged as that IPv4 address too: IPv4-mapped (<c>::ffff:0:0/96</c>),
/// IPv4-compatible (<c>::/96</c>), NAT64 (<c>64:ff9b::/96</c>, and the last 32 bits of <c>64:ff9b:1::/48</c>) and 6to4
/// (<c>2002::/16</c>), so <c>64:ff9b::7f00:1</c> is loopback (a NAT64 gateway would translate it to 127.0.0.1). The
/// check runs in the connect callback of the HTTP
/// handler, on the address actually connected to, so a name that resolves differently later (DNS rebinding) is
/// caught too; <see cref="CheckUrlAsync"/> gives the same answer early, when a connection is saved.
/// </summary>
public sealed class OutboundAddressGuard
{
    /// <summary>Configuration key of the opt-in private networks (comma / semicolon separated CIDRs, or a list).</summary>
    public const string AllowedPrivateNetworksKey = "TaskTrackers:AllowedPrivateNetworks";

    private static readonly IPNetwork[] NeverAllowed =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("224.0.0.0/4"),
        IPNetwork.Parse("240.0.0.0/4"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("::/128"),
        IPNetwork.Parse("::1/128"),
        IPNetwork.Parse("fe80::/10"),
        IPNetwork.Parse("ff00::/8"),
        IPNetwork.Parse("100::/64"),
        IPNetwork.Parse("2001::/32"),
        IPNetwork.Parse("2001:10::/28"),
        IPNetwork.Parse("2001:20::/28"),
        IPNetwork.Parse("2001:db8::/32"),
    ];

    private static readonly IPNetwork[] Private =
    [
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("fc00::/7"),
        IPNetwork.Parse("fec0::/10"),
        IPNetwork.Parse("2001:2::/48"),
        IPNetwork.Parse("64:ff9b:1::/48"),
    ];

    private static readonly IPNetwork Nat64WellKnown = IPNetwork.Parse("64:ff9b::/96");
    private static readonly IPNetwork Nat64LocalUse = IPNetwork.Parse("64:ff9b:1::/48");
    private static readonly IPNetwork SixToFour = IPNetwork.Parse("2002::/16");
    private static readonly IPNetwork Ipv4Compatible = IPNetwork.Parse("::/96");

    private readonly IReadOnlyList<IPNetwork> _allowedPrivate;

    /// <param name="allowedPrivateNetworks">Private networks an operator opened (CIDRs); never loopback or link-local.</param>
    public OutboundAddressGuard(IEnumerable<IPNetwork>? allowedPrivateNetworks = null)
    {
        _allowedPrivate = (allowedPrivateNetworks ?? []).ToList();
    }

    /// <summary>The guard of <see cref="AllowedPrivateNetworksKey"/>; an entry that is not a CIDR or address stops the start-up.</summary>
    public static OutboundAddressGuard FromConfiguration(IConfiguration configuration)
    {
        var section = configuration.GetSection(AllowedPrivateNetworksKey);
        var values = section.GetChildren().Select(c => c.Value).ToList();
        if (!string.IsNullOrWhiteSpace(section.Value)) values.Add(section.Value);
        var networks = values
            .SelectMany(v => (v ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Select(entry => IPNetwork.TryParse(entry, out var network) ? network
                : IPAddress.TryParse(entry, out var address) ? new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)
                : throw new InvalidOperationException($"{AllowedPrivateNetworksKey}: '{entry}' is not an address or CIDR network."));
        return new OutboundAddressGuard(networks);
    }

    /// <summary>Whether a connection to <paramref name="address"/> is permitted.</summary>
    public bool IsPermitted(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (!IsPermittedAsIs(address)) return false;
        return EmbeddedIPv4(address) is not { } embedded || IsPermittedAsIs(embedded);
    }

    private bool IsPermittedAsIs(IPAddress address)
    {
        if (address.Equals(IPAddress.Broadcast) || NeverAllowed.Any(n => n.Contains(address))) return false;
        if (Private.Any(n => n.Contains(address))) return _allowedPrivate.Any(n => n.Contains(address));
        return true;
    }

    /// <summary>
    /// The IPv4 address an IPv6 address carries and that a translator or tunnel would connect to: NAT64
    /// (<c>64:ff9b::/96</c>, the last 32 bits of <c>64:ff9b:1::/48</c>), IPv4-compatible (<c>::/96</c>) and 6to4
    /// (<c>2002:AABB:CCDD::/48</c>); null for any other address.
    /// </summary>
    public static IPAddress? EmbeddedIPv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return null;
        var bytes = address.GetAddressBytes();
        if (Nat64WellKnown.Contains(address) || Nat64LocalUse.Contains(address) || Ipv4Compatible.Contains(address))
            return new IPAddress(bytes.AsSpan(12, 4));
        if (SixToFour.Contains(address)) return new IPAddress(bytes.AsSpan(2, 4));
        return null;
    }

    /// <summary>
    /// Null when <paramref name="url"/> names a permitted host (an address literal, or a name whose every resolved
    /// address is permitted), else the reason. A name that does not resolve here is refused (review r10 B-5): behind
    /// an HTTP proxy the connect-time check sees only the proxy, so a name only the proxy's resolver knows (an
    /// internal host, a metadata alias) would otherwise reach the proxy unchecked.
    /// </summary>
    public async Task<string?> CheckUrlAsync(string? url, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri)) return null;
        var host = uri.IdnHost.Trim('[', ']');
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out var literal)) addresses = [literal];
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken);
            }
            catch (SocketException)
            {
                return $"'{uri.Host}' does not resolve; outbound calls go only to names the backend can resolve to a public address.";
            }
        }
        if (addresses.Length == 0) return $"'{uri.Host}' does not resolve; outbound calls go only to names the backend can resolve to a public address.";
        return addresses.All(IsPermitted) ? null : Refusal(uri.Host);
    }

    /// <summary>
    /// A <see cref="SocketsHttpHandler.ConnectCallback"/> that resolves the host and connects only to a permitted
    /// address (<see cref="HttpRequestException"/> otherwise).
    /// </summary>
    public async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = IPAddress.TryParse(endpoint.Host.Trim('[', ']'), out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken);
        var permitted = addresses.Where(IsPermitted).ToList();
        if (permitted.Count == 0) throw new HttpRequestException(Refusal(endpoint.Host));

        Socket? socket = new(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(permitted.ToArray(), endpoint.Port, cancellationToken);
            var stream = new NetworkStream(socket, ownsSocket: true);
            socket = null; // owned by the stream now
            return stream;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    private static string Refusal(string host) =>
        $"'{host}' is a loopback, link-local, private or reserved address; outbound calls go to public addresses only " +
        $"(private networks: {AllowedPrivateNetworksKey}).";
}
