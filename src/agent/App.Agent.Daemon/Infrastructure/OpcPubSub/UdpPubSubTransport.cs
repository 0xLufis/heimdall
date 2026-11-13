namespace App.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// UDP transport of the OPC UA PubSub driver (UADP, <c>opc.udp://</c>): binds the endpoint's port
/// (address reuse, so other subscribers on the host can listen too) and, for a multicast address, joins
/// the group on <c>NetworkInterface</c> (the default interface when empty). Each datagram is one
/// NetworkMessage. A bound socket stays "connected"; whether a publisher is sending shows in the message
/// counters and the message timeout.
/// </summary>
public sealed class UdpPubSubTransport : IOpcUaPubSubTransport
{
    /// <summary>Largest UADP datagram accepted (the UDP maximum).</summary>
    public const int MaxDatagramSize = 65_507;

    private readonly PlcDriverConfig _config;
    private readonly OpcUaPubSubEndpoint _endpoint;
    private readonly ILogger _logger;
    private UdpClient? _client;

    public UdpPubSubTransport(PlcDriverConfig config, OpcUaPubSubEndpoint endpoint, ILogger logger)
    {
        _config = config;
        _endpoint = endpoint;
        _logger = logger;
    }

    /// <summary>The local port the socket is bound to (0 before <see cref="RunAsync"/> bound it).</summary>
    public int BoundPort => (_client?.Client.LocalEndPoint as IPEndPoint)?.Port ?? 0;

    public async Task RunAsync(Action onConnected, Action<PubSubRawMessage> onMessage, CancellationToken cancellationToken)
    {
        var group = IPAddress.Parse(_endpoint.Host);
        var family = group.AddressFamily;
        var socket = new Socket(family, SocketType.Dgram, ProtocolType.Udp);
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        var client = new UdpClient { Client = socket };
        _client = client;
        try
        {
            if (_endpoint.IsMulticast)
            {
                socket.Bind(new IPEndPoint(family == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any, _endpoint.Port));
                JoinGroup(socket, group, _config.OpcUaPubSub?.NetworkInterface);
            }
            else
            {
                socket.Bind(new IPEndPoint(group, _endpoint.Port));
            }
            _logger.LogDebug("OPC UA PubSub driver {Driver} listening on {Address}:{Port}", _config.Name, _endpoint.Host, BoundPort);
            onConnected();

            while (!cancellationToken.IsCancellationRequested)
            {
                var datagram = await client.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                onMessage(new PubSubRawMessage(datagram.Buffer, datagram.RemoteEndPoint.ToString()));
            }
        }
        finally
        {
            Close();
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
        var client = Interlocked.Exchange(ref _client, null);
        client?.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Close();
        return ValueTask.CompletedTask;
    }
}
