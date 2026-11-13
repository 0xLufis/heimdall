namespace App.Agent.Daemon.Configuration;

using System.Collections.Generic;

/// <summary>Driver kinds understood by <see cref="PlcDriverConfig.Kind"/>.</summary>
public static class PlcDriverKinds
{
    public const string OpcUa = "OpcUa";
    public const string ModbusTcp = "ModbusTcp";
    public const string Ads = "Ads";

    public static readonly IReadOnlyList<string> All = new[] { OpcUa, ModbusTcp, Ads };
}

/// <summary>
/// One PLC connection of the agent (<c>AgentConfig.PlcDrivers</c>). The driver reads its
/// <see cref="Points"/> and the agent publishes them together as one <c>AdsPlcMemoryBlock</c> on
/// <c>heimdall/devices/{id}/plc_memory</c>: a structured value whose field names are the points'
/// <see cref="PlcPointConfig.Field"/> (name them after the station fields the backend recognises,
/// e.g. <c>SpindleRpm</c>, <c>TemperatureC</c>, <c>PartsProduced</c>, <c>MachineState</c>).
/// </summary>
public sealed class PlcDriverConfig
{
    /// <summary>Unique name of the connection (letters, digits, <c>_ . -</c>; at most 64).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary><c>OpcUa</c>, <c>ModbusTcp</c> or <c>Ads</c> (<see cref="PlcDriverKinds"/>).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>A disabled driver is kept in the configuration but not started.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Where the PLC is: <c>opc.tcp://host:4840[/path]</c> (OPC UA), <c>host[:502]</c> (Modbus TCP),
    /// <c>AmsNetId[:port]</c> such as <c>5.80.201.44.1.1:851</c> (ADS).
    /// </summary>
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>
    /// Station the values belong to (machine id, custom identifier, floor-plan handle or name); sent
    /// as block metadata <c>StationId</c>. Optional when the controller is bound to exactly one station.
    /// </summary>
    public string? StationId { get; set; }

    /// <summary>Symbol name of the published block; defaults to <c>{Kind}.{Name}</c>.</summary>
    public string? SymbolName { get; set; }

    /// <summary>How often the latest values are published, in milliseconds (100..3 600 000).</summary>
    public int PublishIntervalMs { get; set; } = 1000;

    /// <summary>Values the driver reads.</summary>
    public List<PlcPointConfig> Points { get; set; } = new();

    /// <summary>OPC UA settings (Kind = OpcUa).</summary>
    public OpcUaDriverOptions? OpcUa { get; set; }

    /// <summary>Modbus TCP settings (Kind = ModbusTcp).</summary>
    public ModbusDriverOptions? Modbus { get; set; }

    /// <summary>ADS settings (Kind = Ads).</summary>
    public AdsDriverOptions? Ads { get; set; }

    /// <summary>The symbol name used for the published block.</summary>
    public string EffectiveSymbolName => string.IsNullOrWhiteSpace(SymbolName) ? $"{Kind}.{Name}" : SymbolName.Trim();
}

/// <summary>One value read from a PLC.</summary>
public sealed class PlcPointConfig
{
    /// <summary>Field name in the published structured value (letters, digits, <c>_ . -</c>; at most 64).</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>
    /// OPC UA node id (<c>ns=2;s=Line1.Speed</c>, <c>i=2258</c>, <c>nsu=urn:...;s=...</c>), ADS symbol
    /// name (<c>MAIN.fSpindleRpm</c>) or Modbus register / coil number (0-based, 0..65535).
    /// </summary>
    public string Address { get; set; } = string.Empty;

    /// <summary>Modbus: <c>HoldingRegister</c> (default), <c>InputRegister</c>, <c>Coil</c>, <c>DiscreteInput</c>.</summary>
    public string? Area { get; set; }

    /// <summary>Modbus: <c>Int16</c>, <c>UInt16</c> (default), <c>Int32</c>, <c>UInt32</c>, <c>Float32</c>, <c>Bool</c>.</summary>
    public string? DataType { get; set; }

    /// <summary>Modbus 32-bit values: <c>ABCD</c> (default, big endian), <c>CDAB</c>, <c>BADC</c>, <c>DCBA</c>.</summary>
    public string? WordOrder { get; set; }

    /// <summary>OPC UA sampling interval / ADS notification cycle in milliseconds (default: the publish interval).</summary>
    public int? SamplingIntervalMs { get; set; }

    /// <summary>OPC UA data change deadband: <c>None</c> (default), <c>Absolute</c>, <c>Percent</c>.</summary>
    public string? DeadbandType { get; set; }

    /// <summary>OPC UA deadband value (engineering units for Absolute, 0..100 for Percent).</summary>
    public double? DeadbandValue { get; set; }

    /// <summary>Numeric values are published as <c>raw * Scale + Offset</c> (double) when either is set.</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>See <see cref="Scale"/>.</summary>
    public double Offset { get; set; }
}

/// <summary>OPC UA session settings.</summary>
public sealed class OpcUaDriverOptions
{
    /// <summary><c>None</c>, <c>Basic256Sha256</c> (default), <c>Aes128_Sha256_RsaOaep</c>, <c>Aes256_Sha256_RsaPss</c>.</summary>
    public string SecurityPolicy { get; set; } = "Basic256Sha256";

    /// <summary><c>None</c>, <c>Sign</c>, <c>SignAndEncrypt</c> (default).</summary>
    public string SecurityMode { get; set; } = "SignAndEncrypt";

    /// <summary>
    /// Required to run with security policy None in the Production environment: the session is then
    /// neither signed nor encrypted and the server is not authenticated.
    /// </summary>
    public bool AllowUnsecured { get; set; }

    /// <summary>User name for a UserName identity token; anonymous when empty.</summary>
    public string? UserName { get; set; }

    /// <summary>Password for <see cref="UserName"/>.</summary>
    public string? Password { get; set; }

    /// <summary>
    /// PEM certificates (server certificates or their CAs) trusted for this server, in addition to the
    /// agent's <c>TrustedCaCertificatesPem</c>. Without a match the session is refused and the server
    /// certificate is copied to <c>&lt;state dir&gt;/opcua/pki/rejected</c> for review.
    /// </summary>
    public string? TrustedServerCertificatesPem { get; set; }

    /// <summary>Subscription publishing interval in milliseconds (default: the driver's publish interval).</summary>
    public int? PublishingIntervalMs { get; set; }

    /// <summary>Session timeout requested from the server in milliseconds.</summary>
    public int SessionTimeoutMs { get; set; } = 60_000;

    /// <summary>Keep-alive interval in milliseconds; a missed keep-alive closes the session and starts a reconnect.</summary>
    public int KeepAliveIntervalMs { get; set; } = 5_000;

    /// <summary>Timeout of a single service call in milliseconds.</summary>
    public int OperationTimeoutMs { get; set; } = 15_000;
}

/// <summary>Modbus TCP settings.</summary>
public sealed class ModbusDriverOptions
{
    /// <summary>Unit identifier (slave address) 0..255; 1 by default, 255 for many TCP-native devices.</summary>
    public int UnitId { get; set; } = 1;

    /// <summary>Poll interval in milliseconds (default: the driver's publish interval).</summary>
    public int? PollIntervalMs { get; set; }

    /// <summary>Response timeout in milliseconds.</summary>
    public int TimeoutMs { get; set; } = 3_000;

    /// <summary>Largest register block read with one request (1..125).</summary>
    public int MaxRegistersPerRead { get; set; } = 120;

    /// <summary>Unused registers between two points that are still read in one request.</summary>
    public int MaxGap { get; set; } = 5;
}

/// <summary>Beckhoff ADS settings.</summary>
public sealed class AdsDriverOptions
{
    /// <summary>
    /// <c>System</c> (default): use the AMS router of the host (TwinCAT XAR / ADS router service on
    /// Windows). <c>Embedded</c>: start Beckhoff's managed TCP router in the agent (Linux, hosts without
    /// TwinCAT); needs <see cref="LocalAmsNetId"/> and <see cref="RemoteHost"/>, and the PLC needs a
    /// static route back to this host.
    /// </summary>
    public string RouterMode { get; set; } = "System";

    /// <summary>Embedded router: AMS Net ID of this host (e.g. <c>192.168.1.20.1.1</c>).</summary>
    public string? LocalAmsNetId { get; set; }

    /// <summary>Embedded router: IP address or host name of the PLC.</summary>
    public string? RemoteHost { get; set; }

    /// <summary>Embedded router: local TCP port of the router (default 48898).</summary>
    public int RouterTcpPort { get; set; } = 48898;

    /// <summary>Timeout of one ADS request in milliseconds.</summary>
    public int TimeoutMs { get; set; } = 5_000;

    /// <summary><c>Notification</c> (default, ADS device notifications on change) or <c>Poll</c>.</summary>
    public string ReadMode { get; set; } = "Notification";
}
