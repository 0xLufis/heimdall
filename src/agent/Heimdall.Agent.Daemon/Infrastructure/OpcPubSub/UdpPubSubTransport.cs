namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// UDP transport of the OPC UA PubSub driver (UADP, <c>opc.udp://</c>): binds the endpoint's port
/// (address reuse, so other subscribers on the host can listen too) and, for a multicast address, joins
/// the group on <c>NetworkInterface</c> (the default interface when empty). Each datagram is one
/// NetworkMessage. A multicast socket is bound to every address of the port, so it hands on only the
/// datagrams whose destination is its group: unicast datagrams to the port and other groups on the same
/// port are dropped (on Linux, which by default delivers every group joined on the host to every socket
/// of the port, <c>IP_MULTICAST_ALL</c> is also turned off). A bound socket stays "connected"; whether a
/// publisher is sending shows in the message counters and the message timeout.
/// </summary>
public sealed class UdpPubSubTransport : IOpcUaPubSubTransport
{
    /// <summary>Largest UADP datagram accepted (the UDP maximum).</summary>
    public const int MaxDatagramSize = 65_507;

    // Linux socket options (ip(7), ipv6(7)): IP_MULTICAST_ALL and IPV6_MULTICAST_ALL.
    private const int IpProtocolIp = 0, IpMulticastAll = 49, IpProtocolIpv6 = 41, Ipv6MulticastAll = 29;

    private readonly PlcDriverConfig _config;
    private readonly OpcUaPubSubEndpoint _endpoint;
    private readonly ILogger _logger;
    private Socket? _socket;

    public UdpPubSubTransport(PlcDriverConfig config, OpcUaPubSubEndpoint endpoint, ILogger logger)
    {
        _config = config;
        _endpoint = endpoint;
        _logger = logger;
    }

    /// <summary>The local port the socket is bound to (0 before <see cref="RunAsync"/> bound it).</summary>
    public int BoundPort => (_socket?.LocalEndPoint as IPEndPoint)?.Port ?? 0;

    public async Task RunAsync(Action onConnected, Action<PubSubRawMessage> onMessage, CancellationToken cancellationToken)
    {
        var group = IPAddress.Parse(_endpoint.Host);
        var family = group.AddressFamily;
        var any = family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        bool multicast = _endpoint.IsMulticast;
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        _socket = socket;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            if (multicast)
            {
                if (!RestrictToJoinedGroups(socket))
                {
                    _logger.LogDebug("OPC UA PubSub driver {Driver}: IP_MULTICAST_ALL could not be turned off; datagrams are filtered by destination only", _config.Name);
                }
                socket.Bind(new IPEndPoint(any, _endpoint.Port));
                JoinGroup(socket, group, _config.OpcUaPubSub?.NetworkInterface);
            }
            else
            {
                socket.Bind(new IPEndPoint(group, _endpoint.Port));
            }
            _logger.LogDebug("OPC UA PubSub driver {Driver} listening on {Address}:{Port}", _config.Name, _endpoint.Host, BoundPort);
            onConnected();

            var buffer = new byte[ushort.MaxValue + 1];
            var sender = new IPEndPoint(any, 0);
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await socket.ReceiveMessageFromAsync(buffer, SocketFlags.None, sender, cancellationToken).ConfigureAwait(false);
                if (multicast && !IsSentToGroup(group, received.PacketInformation.Address))
                {
                    _logger.LogDebug("OPC UA PubSub driver {Driver}: dropped a datagram from {Sender} to {Destination}, not to {Group}",
                        _config.Name, received.RemoteEndPoint, received.PacketInformation.Address, group);
                    continue;
                }
                onMessage(new PubSubRawMessage(buffer.AsSpan(0, received.ReceivedBytes).ToArray(), received.RemoteEndPoint.ToString() ?? string.Empty));
            }
        }
        finally
        {
            Close();
        }
    }

    /// <summary>
    /// True when a datagram's destination address (<paramref name="destination"/>, from the packet
    /// information) is the multicast group itself; false for unicast datagrams to the port, other groups
    /// and an unknown destination.
    /// </summary>
    public static bool IsSentToGroup(IPAddress group, IPAddress? destination)
    {
        ArgumentNullException.ThrowIfNull(group);
        return destination != null && destination.AddressFamily == group.AddressFamily &&
            destination.GetAddressBytes().AsSpan().SequenceEqual(group.GetAddressBytes());
    }

    /// <summary>
    /// Linux: turns <c>IP_MULTICAST_ALL</c> (IPv4) or <c>IPV6_MULTICAST_ALL</c> off, so the socket receives
    /// only the multicast groups it joined itself and not every group joined on the host for its port (the
    /// Linux default). Other systems filter multicast per socket already. False when the option could not be
    /// set (IPV6_MULTICAST_ALL needs Linux 4.20); the destination check still applies then.
    /// </summary>
    public static bool RestrictToJoinedGroups(Socket socket)
    {
        ArgumentNullException.ThrowIfNull(socket);
        if (!OperatingSystem.IsLinux()) return true;
        try
        {
            if (socket.AddressFamily == AddressFamily.InterNetworkV6) socket.SetRawSocketOption(IpProtocolIpv6, Ipv6MulticastAll, BitConverter.GetBytes(0));
            else socket.SetRawSocketOption(IpProtocolIp, IpMulticastAll, BitConverter.GetBytes(0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static void JoinGroup(Socket socket, IPAddress group, string? networkInterface)
    {
        if (group.AddressFamily == AddressFamily.InterNetworkV6)
        {
            int index = string.IsNullOrWhiteSpace(networkInterface) ? 0 : FindInterface(networkInterface).GetIPProperties().GetIPv6Properties().Index;
            socket.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.AddMembership, new IPv6MulticastOption(group, index));
            return;
        }

        IPAddress local = IPAddress.Any;
        if (!string.IsNullOrWhiteSpace(networkInterface))
        {
            local = IPAddress.TryParse(networkInterface.Trim(), out var address)
                ? address
                : FindInterface(networkInterface).GetIPProperties().UnicastAddresses.Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                  ?? throw new InvalidOperationException($"network interface '{networkInterface}' has no IPv4 address");
        }
        socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(group, local));
    }

    private static NetworkInterface FindInterface(string name) =>
        NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => string.Equals(n.Name, name.Trim(), StringComparison.OrdinalIgnoreCase) || string.Equals(n.Id, name.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidOperationException($"network interface '{name}' not found");

    private void Close()
    {
        var socket = Interlocked.Exchange(ref _socket, null);
        socket?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }
}
