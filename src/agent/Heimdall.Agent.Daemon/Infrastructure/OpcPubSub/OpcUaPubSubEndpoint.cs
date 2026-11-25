namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using global::Opc.Ua;

/// <summary>Transport of an OPC UA PubSub driver, chosen by the endpoint's scheme.</summary>
public enum PubSubTransportKind
{
    /// <summary><c>mqtt://</c> or <c>mqtts://</c>: a broker (MQTT 3.1.1 / 5).</summary>
    Mqtt,
    /// <summary><c>opc.udp://</c>: UADP datagrams, multicast or unicast.</summary>
    Udp
}

/// <summary>A parsed <c>PlcDriverConfig.Endpoint</c> of an OPC UA PubSub driver.</summary>
public sealed record OpcUaPubSubEndpoint(PubSubTransportKind Transport, string Host, int Port, bool UseTls)
{
    public const int DefaultMqttPort = 1883;
    public const int DefaultMqttsPort = 8883;
    public const int DefaultUdpPort = 4840;

    /// <summary>UDP: the address is an IPv4 / IPv6 multicast group the driver joins.</summary>
    public bool IsMulticast => Transport == PubSubTransportKind.Udp && IPAddress.TryParse(Host, out var address) &&
        (address.IsIPv6Multicast || (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && (address.GetAddressBytes()[0] & 0xF0) == 0xE0));

    /// <summary>Parses <c>mqtt://host[:port]</c>, <c>mqtts://host[:port]</c> or <c>opc.udp://address[:port]</c>.</summary>
    /// <exception cref="ArgumentException">Not one of those forms.</exception>
    public static OpcUaPubSubEndpoint Parse(string? endpoint)
    {
        var text = (endpoint ?? string.Empty).Trim();
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) || uri.AbsolutePath.Length > 1 || uri.Query.Length > 0 || uri.UserInfo.Length > 0)
        {
            throw new ArgumentException($"'{endpoint}' is not mqtt://host[:port], mqtts://host[:port] or opc.udp://address[:port]");
        }
        string host = uri.Host.Trim('[', ']');
        switch (uri.Scheme)
        {
            case "mqtt":
                return new OpcUaPubSubEndpoint(PubSubTransportKind.Mqtt, host, uri.IsDefaultPort || uri.Port <= 0 ? DefaultMqttPort : uri.Port, false);
            case "mqtts":
                return new OpcUaPubSubEndpoint(PubSubTransportKind.Mqtt, host, uri.IsDefaultPort || uri.Port <= 0 ? DefaultMqttsPort : uri.Port, true);
            case "opc.udp":
                if (!IPAddress.TryParse(host, out _))
                {
                    throw new ArgumentException($"'{endpoint}': opc.udp needs an IP address (a multicast group such as 239.0.0.1, or 0.0.0.0 for unicast)");
                }
                return new OpcUaPubSubEndpoint(PubSubTransportKind.Udp, host, uri.IsDefaultPort || uri.Port <= 0 ? DefaultUdpPort : uri.Port, false);
            default:
                throw new ArgumentException($"'{endpoint}' is not mqtt://host[:port], mqtts://host[:port] or opc.udp://address[:port]");
        }
    }

    /// <summary>OPC UA built-in types a configured DataSet field may declare.</summary>
    public static readonly IReadOnlyList<BuiltInType> FieldTypes = new[]
    {
        BuiltInType.Boolean, BuiltInType.SByte, BuiltInType.Byte, BuiltInType.Int16, BuiltInType.UInt16, BuiltInType.Int32,
        BuiltInType.UInt32, BuiltInType.Int64, BuiltInType.UInt64, BuiltInType.Float, BuiltInType.Double, BuiltInType.String,
        BuiltInType.DateTime, BuiltInType.Guid, BuiltInType.ByteString, BuiltInType.StatusCode, BuiltInType.LocalizedText,
        BuiltInType.QualifiedName, BuiltInType.NodeId, BuiltInType.Variant
    };

    /// <summary>The built-in type named <paramref name="name"/> (case-insensitive); <see cref="BuiltInType.Variant"/> when empty, null when unknown.</summary>
    public static BuiltInType? ParseFieldType(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return BuiltInType.Variant;
        var trimmed = name.Trim();
        return FieldTypes.Cast<BuiltInType?>().FirstOrDefault(t => string.Equals(t.ToString(), trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
