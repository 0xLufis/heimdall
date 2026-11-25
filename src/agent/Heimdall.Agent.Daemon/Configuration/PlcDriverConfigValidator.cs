namespace Heimdall.Agent.Daemon.Configuration;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Heimdall.Agent.Daemon.Infrastructure.Modbus;
using Heimdall.Agent.Daemon.Infrastructure.Opc;
using Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;
using Heimdall.Agent.Daemon.Infrastructure.Plc;

/// <summary>
/// Checks <see cref="AgentConfig.PlcDrivers"/> for <see cref="AgentConfigValidator"/>. Every problem
/// that would stop an enabled driver from running safely is an error: a configuration update containing
/// one is refused; on load the affected driver is disabled (kept in the file, <c>Enabled = false</c>) so
/// the other drivers and the rest of the agent keep running. Problems of disabled drivers are warnings.
/// </summary>
public static partial class PlcDriverConfigValidator
{
    public const int MaxDrivers = 32;
    public const int MaxPointsPerDriver = 1000;

    public static readonly IReadOnlyList<string> SecurityPolicies = new[] { "None", "Basic256Sha256", "Aes128_Sha256_RsaOaep", "Aes256_Sha256_RsaPss" };
    public static readonly IReadOnlyList<string> SecurityModes = new[] { "None", "Sign", "SignAndEncrypt" };
    public static readonly IReadOnlyList<string> DeadbandTypes = new[] { "None", "Absolute", "Percent" };
    public static readonly IReadOnlyList<string> AdsRouterModes = new[] { "System", "Embedded" };
    public static readonly IReadOnlyList<string> AdsReadModes = new[] { "Notification", "Poll" };
    public static readonly IReadOnlyList<string> PubSubEncodings = new[] { "Json", "Uadp" };
    public static readonly IReadOnlyList<string> PubSubMetaDataSources = new[] { "Configured", "Publisher" };
    public static readonly IReadOnlyList<string> PubSubFieldEncodings = new[] { "Variant", "RawData", "DataValue" };

    [GeneratedRegex(@"^[A-Za-z0-9_.\-]{1,64}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\-]{0,63}$")]
    private static partial Regex FieldPattern();

    [GeneratedRegex(@"^\d{1,3}(\.\d{1,3}){5}$")]
    private static partial Regex AmsNetIdPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_.\[\]^]*$")]
    private static partial Regex AdsSymbolPattern();

    /// <summary>A plain instance path of at least two identifiers (<c>MAIN.fbBridge</c>): no index, dereference or empty part.</summary>
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)+$")]
    private static partial Regex AdsInstancePathPattern();

    /// <summary>Whether <paramref name="path"/> is a usable <see cref="AdsDriverOptions.BridgeInstance"/>.</summary>
    public static bool IsAdsInstancePath(string? path) => path is { Length: <= 200 } && AdsInstancePathPattern().IsMatch(path);

    internal static void Inspect(AgentConfig config, List<ConfigIssue> issues, bool repair)
    {
        if (config.PlcDrivers == null)
        {
            issues.Add(new ConfigIssue(nameof(AgentConfig.PlcDrivers), "is null", true, repair ? "reset to an empty list" : null));
            if (repair) config.PlcDrivers = new List<PlcDriverConfig>();
            return;
        }

        if (config.PlcDrivers.Count > MaxDrivers)
        {
            issues.Add(new ConfigIssue(nameof(AgentConfig.PlcDrivers), $"{config.PlcDrivers.Count} drivers exceed the limit of {MaxDrivers}", true,
                repair ? $"drivers after the first {MaxDrivers} disabled" : null));
            if (repair)
            {
                foreach (var extra in config.PlcDrivers.Skip(MaxDrivers).Where(d => d != null)) extra.Enabled = false;
            }
        }

        bool production = string.Equals(config.Environment, "Production", StringComparison.OrdinalIgnoreCase);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var blocks = new Dictionary<string, string>(StringComparer.Ordinal);
        string? embeddedNetId = null;
        for (int i = 0; i < config.PlcDrivers.Count; i++)
        {
            var driver = config.PlcDrivers[i];
            string prefix = $"{nameof(AgentConfig.PlcDrivers)}[{i}]";
            if (driver == null)
            {
                issues.Add(new ConfigIssue(prefix, "is null", true, repair ? "removed" : null));
                if (repair) { config.PlcDrivers.RemoveAt(i); i--; }
                continue;
            }

            var problems = new List<(string Field, string Problem, bool IsError)>();
            CheckDriver(driver, production, names, ref embeddedNetId, problems);
            if (driver.Enabled && !problems.Any(p => p.IsError)) CheckBlockIdentity(driver, blocks, problems);
            if (problems.Count == 0) continue;

            prefix = $"{prefix} ({Printable(driver.Name)})";
            bool hasError = problems.Any(p => p.IsError);
            bool disable = repair && hasError && driver.Enabled;
            foreach (var (field, problem, isError) in problems)
            {
                // A disabled driver does not run: its problems are reported, not refused.
                issues.Add(new ConfigIssue($"{prefix}.{field}".TrimEnd('.'), problem, isError && driver.Enabled, disable && isError ? "driver disabled" : null));
            }
            if (disable) driver.Enabled = false;
        }
    }

    private static void CheckDriver(PlcDriverConfig driver, bool production, HashSet<string> names, ref string? embeddedNetId,
        List<(string, string, bool)> problems)
    {
        void Error(string field, string problem) => problems.Add((field, problem, true));
        void Warning(string field, string problem) => problems.Add((field, problem, false));

        if (string.IsNullOrWhiteSpace(driver.Name) || !NamePattern().IsMatch(driver.Name))
        {
            Error(nameof(driver.Name), "must be 1-64 letters, digits, '_', '.' or '-'");
        }
        else if (!names.Add(driver.Name))
        {
            Error(nameof(driver.Name), "is used by another driver");
        }

        string? kind = PlcDriverKinds.All.FirstOrDefault(k => string.Equals(k, driver.Kind?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (kind == null)
        {
            Error(nameof(driver.Kind), $"'{Printable(driver.Kind)}' is not one of {string.Join(", ", PlcDriverKinds.All)}");
            return;
        }
        driver.Kind = kind;

        if (driver.PublishIntervalMs is < 100 or > 3_600_000) Error(nameof(driver.PublishIntervalMs), $"{driver.PublishIntervalMs} is outside 100..3600000");
        if (driver.StationId != null && (driver.StationId.Length > 200 || HasControlCharacters(driver.StationId))) Error(nameof(driver.StationId), "is longer than 200 characters or contains control characters");
        if (driver.SymbolName != null && (driver.SymbolName.Length > 200 || HasControlCharacters(driver.SymbolName))) Error(nameof(driver.SymbolName), "is longer than 200 characters or contains control characters");

        switch (kind)
        {
            case PlcDriverKinds.OpcUa:
                CheckOpcUa(driver, production, Error, Warning);
                break;
            case PlcDriverKinds.ModbusTcp:
                CheckModbus(driver, Error);
                break;
            case PlcDriverKinds.Ads:
                CheckAds(driver, ref embeddedNetId, Error);
                break;
            case PlcDriverKinds.OpcUaPubSub:
                CheckOpcUaPubSub(driver, production, Error, Warning);
                break;
        }

        if (driver.Points == null || driver.Points.Count == 0)
        {
            Error(nameof(driver.Points), "is empty");
            return;
        }
        if (driver.Points.Count > MaxPointsPerDriver) Error(nameof(driver.Points), $"{driver.Points.Count} points exceed the limit of {MaxPointsPerDriver}");

        var fields = new HashSet<string>(StringComparer.Ordinal);
        for (int j = 0; j < driver.Points.Count; j++)
        {
            var point = driver.Points[j];
            string at = $"{nameof(driver.Points)}[{j}]";
            if (point == null) { Error(at, "is null"); continue; }
            if (string.IsNullOrWhiteSpace(point.Field) || !FieldPattern().IsMatch(point.Field)) Error($"{at}.Field", "must start with a letter or '_' and be at most 64 letters, digits, '_', '.' or '-'");
            else if (!fields.Add(point.Field)) Error($"{at}.Field", $"'{point.Field}' is used by another point of this driver");
            if (string.IsNullOrWhiteSpace(point.Address) || point.Address.Length > 512 || HasControlCharacters(point.Address)) { Error($"{at}.Address", "is empty, longer than 512 characters or contains control characters"); continue; }
            if (!double.IsFinite(point.Scale) || point.Scale == 0) Error($"{at}.Scale", "must be a finite number other than 0");
            if (!double.IsFinite(point.Offset)) Error($"{at}.Offset", "must be a finite number");
            if (point.SamplingIntervalMs is < 0 or > 3_600_000) Error($"{at}.SamplingIntervalMs", $"{point.SamplingIntervalMs} is outside 0..3600000");

            switch (kind)
            {
                case PlcDriverKinds.OpcUa:
                    CheckOpcUaPoint(point, at, Error);
                    break;
                case PlcDriverKinds.ModbusTcp:
                    try { ModbusReadPlan.Parse(point); }
                    catch (ArgumentException ex) { Error(at, ex.Message); }
                    break;
                case PlcDriverKinds.Ads:
                    if (!AdsSymbolPattern().IsMatch(point.Address.Trim())) Error($"{at}.Address", $"'{Printable(point.Address)}' is not an ADS symbol path (e.g. MAIN.fSpeed)");
                    break;
                case PlcDriverKinds.OpcUaPubSub:
                    CheckOpcUaPubSubPoint(driver, point, at, Error);
                    break;
            }
        }
    }

    /// <summary>
    /// The backend tells PLC blocks apart by AMS address and symbol name (its change gate and the coalescing
    /// key of the ingestion queue): two enabled drivers publishing the same identity would suppress or
    /// replace each other's blocks. Non-ADS blocks have no AMS address, so their symbol names must differ.
    /// </summary>
    private static void CheckBlockIdentity(PlcDriverConfig driver, Dictionary<string, string> blocks, List<(string, string, bool)> problems)
    {
        var (netId, port) = driver.Kind == PlcDriverKinds.Ads ? PlcMemoryBlockBuilder.SplitAmsAddress(driver.Endpoint) : (string.Empty, 0u);
        string symbol = driver.EffectiveSymbolName;
        string identity = $"{netId}:{port}:{symbol}";
        if (blocks.TryGetValue(identity, out var other))
        {
            problems.Add((nameof(driver.SymbolName), $"'{Printable(symbol)}' is already the block symbol of driver '{Printable(other)}'" +
                (netId.Length > 0 ? $" for {netId}:{port}" : string.Empty) + "; give each driver its own SymbolName", true));
            return;
        }
        blocks[identity] = driver.Name;
    }

    private static void CheckOpcUaPubSub(PlcDriverConfig driver, bool production, Action<string, string> error, Action<string, string> warning)
    {
        OpcUaPubSubEndpoint? endpoint = null;
        try { endpoint = OpcUaPubSubEndpoint.Parse(driver.Endpoint); }
        catch (ArgumentException ex) { error(nameof(driver.Endpoint), ex.Message); }

        var options = driver.OpcUaPubSub ??= new OpcUaPubSubDriverOptions();
        string? encoding = Canonical(PubSubEncodings, options.Encoding);
        if (encoding == null) error("OpcUaPubSub.Encoding", $"'{Printable(options.Encoding)}' is not one of {string.Join(", ", PubSubEncodings)}");
        else options.Encoding = encoding;
        string? source = Canonical(PubSubMetaDataSources, options.MetaDataSource);
        if (source == null) error("OpcUaPubSub.MetaDataSource", $"'{Printable(options.MetaDataSource)}' is not one of {string.Join(", ", PubSubMetaDataSources)}");
        else options.MetaDataSource = source;
        string? fieldEncoding = Canonical(PubSubFieldEncodings, options.FieldEncoding);
        if (fieldEncoding == null) error("OpcUaPubSub.FieldEncoding", $"'{Printable(options.FieldEncoding)}' is not one of {string.Join(", ", PubSubFieldEncodings)}");
        else options.FieldEncoding = fieldEncoding;

        if (options.WriterGroupId is < 0 or > ushort.MaxValue) error("OpcUaPubSub.WriterGroupId", $"{options.WriterGroupId} is outside 0..65535 (0 = any)");
        if (options.DataSetWriterId is < 0 or > ushort.MaxValue) error("OpcUaPubSub.DataSetWriterId", $"{options.DataSetWriterId} is outside 0..65535 (0 = any)");
        if (options.PublisherId != null && (options.PublisherId.Length > 256 || HasControlCharacters(options.PublisherId))) error("OpcUaPubSub.PublisherId", "is longer than 256 characters or contains control characters");
        if (options.MessageTimeoutMs is < 1_000 or > 3_600_000) error("OpcUaPubSub.MessageTimeoutMs", $"{options.MessageTimeoutMs} is outside 1000..3600000");
        if (encoding == "Json" && options.WriterGroupId != 0) warning("OpcUaPubSub.WriterGroupId", "is ignored for JSON messages (they carry no WriterGroupId)");

        if (endpoint?.Transport == PubSubTransportKind.Mqtt)
        {
            if (!IsMqttTopicFilter(options.Topic)) error("OpcUaPubSub.Topic", $"'{Printable(options.Topic)}' is not an MQTT topic filter ('+' and '#' only as whole levels, '#' last)");
            if (!string.IsNullOrEmpty(options.MetaDataTopic) && !IsMqttTopicFilter(options.MetaDataTopic)) error("OpcUaPubSub.MetaDataTopic", $"'{Printable(options.MetaDataTopic)}' is not an MQTT topic filter");
            if (options.UserName is { Length: > 256 }) error("OpcUaPubSub.UserName", "is longer than 256 characters");
            if (!string.IsNullOrEmpty(options.Password) && string.IsNullOrEmpty(options.UserName)) error("OpcUaPubSub.Password", "is set without a UserName");
            if (options.ClientId != null && (options.ClientId.Length is 0 or > 128 || HasControlCharacters(options.ClientId))) error("OpcUaPubSub.ClientId", "must be 1-128 characters without control characters");
            if (!endpoint.UseTls)
            {
                if (!string.IsNullOrEmpty(options.UserName)) warning("OpcUaPubSub.UserName", "is sent in clear text over mqtt:// (use mqtts://)");
                if (!string.IsNullOrWhiteSpace(options.TrustedBrokerCertificatesPem) || !string.IsNullOrWhiteSpace(options.ClientCertificatePath)) warning("OpcUaPubSub.TrustedBrokerCertificatesPem", "TLS settings are ignored for mqtt:// (use mqtts://)");
            }
            if (!string.IsNullOrWhiteSpace(options.TrustedBrokerCertificatesPem) && !AgentConfigValidator.IsParseableCertificateBundle(options.TrustedBrokerCertificatesPem))
            {
                error("OpcUaPubSub.TrustedBrokerCertificatesPem", "contains no parseable PEM certificate");
            }
            if (options.ClientCertificatePath != null && (options.ClientCertificatePath.Length is 0 or > 1024 || HasControlCharacters(options.ClientCertificatePath))) error("OpcUaPubSub.ClientCertificatePath", "must be a file path of at most 1024 characters");
            if (!string.IsNullOrEmpty(options.NetworkInterface)) warning("OpcUaPubSub.NetworkInterface", "is used for UDP only");
        }
        else if (endpoint?.Transport == PubSubTransportKind.Udp)
        {
            if (encoding == "Json") error("OpcUaPubSub.Encoding", "must be Uadp for opc.udp:// (JSON is sent through an MQTT broker)");
            if (!string.IsNullOrEmpty(options.Topic) || !string.IsNullOrEmpty(options.MetaDataTopic)) warning("OpcUaPubSub.Topic", "is used for MQTT only");
            if (!string.IsNullOrEmpty(options.UserName)) warning("OpcUaPubSub.UserName", "is used for MQTT only");
            if (options.NetworkInterface != null && (options.NetworkInterface.Length is 0 or > 256 || HasControlCharacters(options.NetworkInterface))) error("OpcUaPubSub.NetworkInterface", "must be an interface name or IP address");
        }

        if (endpoint != null && !endpoint.UseTls && production && !options.AllowUnsecured)
        {
            error("OpcUaPubSub.AllowUnsecured", $"{(endpoint.Transport == PubSubTransportKind.Udp ? "opc.udp" : "mqtt")}:// (messages unsigned and unencrypted, publisher not authenticated) needs AllowUnsecured in the Production environment");
        }

        if (source == "Publisher")
        {
            if (options.DataSetWriterId == 0) error("OpcUaPubSub.DataSetWriterId", "is required for MetaDataSource Publisher (DataSetMetaData is sent per DataSetWriter)");
            if (options.DataSetFields is { Count: > 0 }) warning("OpcUaPubSub.DataSetFields", "is ignored for MetaDataSource Publisher");
            if (endpoint?.Transport == PubSubTransportKind.Mqtt && string.IsNullOrEmpty(options.MetaDataTopic)) warning("OpcUaPubSub.MetaDataTopic", "is empty: DataSetMetaData is expected on Topic");
            return;
        }

        if (options.DataSetFields == null)
        {
            options.DataSetFields = new List<PubSubFieldConfig>();
            return;
        }
        if (options.DataSetFields.Count > MaxPointsPerDriver) error("OpcUaPubSub.DataSetFields", $"{options.DataSetFields.Count} fields exceed the limit of {MaxPointsPerDriver}");
        var names = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < options.DataSetFields.Count; i++)
        {
            var field = options.DataSetFields[i];
            string at = $"OpcUaPubSub.DataSetFields[{i}]";
            if (field == null) { error(at, "is null"); continue; }
            if (!IsPubSubFieldName(field.Name)) error($"{at}.Name", "is empty, longer than 256 characters or contains control characters");
            else if (!names.Add(field.Name)) error($"{at}.Name", $"'{Printable(field.Name)}' is listed twice");
            if (OpcUaPubSubEndpoint.ParseFieldType(field.DataType) == null) error($"{at}.DataType", $"'{Printable(field.DataType)}' is not one of {string.Join(", ", OpcUaPubSubEndpoint.FieldTypes)}");
            else if (fieldEncoding == "RawData" && string.IsNullOrWhiteSpace(field.DataType)) error($"{at}.DataType", "is required for FieldEncoding RawData");
        }
    }

    private static void CheckOpcUaPubSubPoint(PlcDriverConfig driver, PlcPointConfig point, string at, Action<string, string> error)
    {
        var options = driver.OpcUaPubSub ?? new OpcUaPubSubDriverOptions();
        if (!IsPubSubFieldName(point.Address)) error($"{at}.Address", "must be the DataSet field name (at most 256 characters, no control characters)");
        if (OpcUaPubSubEndpoint.ParseFieldType(point.DataType) == null) error($"{at}.DataType", $"'{Printable(point.DataType)}' is not one of {string.Join(", ", OpcUaPubSubEndpoint.FieldTypes)}");

        bool configured = string.Equals(options.MetaDataSource, "Configured", StringComparison.OrdinalIgnoreCase);
        if (!configured) return;
        if (options.DataSetFields is { Count: > 0 } fields)
        {
            if (!fields.Any(f => f != null && string.Equals(f.Name, point.Address, StringComparison.Ordinal))) error($"{at}.Address", $"'{Printable(point.Address)}' is not one of OpcUaPubSub.DataSetFields");
        }
        else if (string.Equals(options.FieldEncoding, "RawData", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(point.DataType))
        {
            error($"{at}.DataType", "is required for FieldEncoding RawData");
        }
    }

    private static bool IsPubSubFieldName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 256 && !HasControlCharacters(name);

    /// <summary>An MQTT topic filter: 1-1024 characters, '+' and '#' only as whole levels, '#' only last.</summary>
    public static bool IsMqttTopicFilter(string? topic)
    {
        if (string.IsNullOrEmpty(topic) || topic.Length > 1024 || HasControlCharacters(topic)) return false;
        var levels = topic.Split('/');
        for (int i = 0; i < levels.Length; i++)
        {
            var level = levels[i];
            if (level.Contains('#') && (level != "#" || i != levels.Length - 1)) return false;
            if (level.Contains('+') && level != "+") return false;
        }
        return true;
    }

    private static void CheckOpcUa(PlcDriverConfig driver, bool production, Action<string, string> error, Action<string, string> warning)
    {
        if (!Uri.TryCreate(driver.Endpoint?.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "opc.tcp" || string.IsNullOrEmpty(uri.Host))
        {
            error(nameof(driver.Endpoint), $"'{Printable(driver.Endpoint)}' is not an opc.tcp://host[:port] URL");
        }

        var options = driver.OpcUa ??= new OpcUaDriverOptions();
        string? policy = Canonical(SecurityPolicies, options.SecurityPolicy);
        string? mode = Canonical(SecurityModes, options.SecurityMode);
        if (policy == null) error("OpcUa.SecurityPolicy", $"'{Printable(options.SecurityPolicy)}' is not one of {string.Join(", ", SecurityPolicies)}");
        else options.SecurityPolicy = policy;
        if (mode == null) error("OpcUa.SecurityMode", $"'{Printable(options.SecurityMode)}' is not one of {string.Join(", ", SecurityModes)}");
        else options.SecurityMode = mode;

        if (policy != null && mode != null)
        {
            if ((policy == "None") != (mode == "None"))
            {
                error("OpcUa.SecurityMode", $"security policy {policy} needs security mode {(policy == "None" ? "None" : "Sign or SignAndEncrypt")}");
            }
            else if (policy == "None" && production && !options.AllowUnsecured)
            {
                error("OpcUa.SecurityPolicy", "None (unsigned, unencrypted, server not authenticated) needs AllowUnsecured in the Production environment");
            }
            else if (policy == "None" && !string.IsNullOrEmpty(options.UserName))
            {
                warning("OpcUa.UserName", "is sent over an unsecured channel (security policy None)");
            }
        }

        if (!string.IsNullOrWhiteSpace(options.TrustedServerCertificatesPem) && !AgentConfigValidator.IsParseableCertificateBundle(options.TrustedServerCertificatesPem))
        {
            error("OpcUa.TrustedServerCertificatesPem", "contains no parseable PEM certificate");
        }
        if (options.UserName is { Length: > 256 }) error("OpcUa.UserName", "is longer than 256 characters");
        if (options.PublishingIntervalMs is < 50 or > 3_600_000) error("OpcUa.PublishingIntervalMs", $"{options.PublishingIntervalMs} is outside 50..3600000");
        if (options.SessionTimeoutMs is < 10_000 or > 3_600_000) error("OpcUa.SessionTimeoutMs", $"{options.SessionTimeoutMs} is outside 10000..3600000");
        if (options.KeepAliveIntervalMs is < 500 or > 600_000) error("OpcUa.KeepAliveIntervalMs", $"{options.KeepAliveIntervalMs} is outside 500..600000");
        if (options.OperationTimeoutMs is < 1_000 or > 600_000) error("OpcUa.OperationTimeoutMs", $"{options.OperationTimeoutMs} is outside 1000..600000");
    }

    private static void CheckOpcUaPoint(PlcPointConfig point, string at, Action<string, string> error)
    {
        var address = point.Address.Trim();
        if (address.StartsWith("nsu=", StringComparison.Ordinal))
        {
            // Resolved against the server's namespace table at connect; check the form only.
            if (!address.Contains(';', StringComparison.Ordinal)) error($"{at}.Address", $"'{Printable(address)}' is not nsu=<namespace URI>;<identifier>");
        }
        else
        {
            try { OpcUaPlcDriver.ParseNodeId(address, null); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or global::Opc.Ua.ServiceResultException)
            {
                error($"{at}.Address", $"'{Printable(address)}' is not an OPC UA node id (ns=2;s=Name, i=2258)");
            }
        }

        string? deadband = Canonical(DeadbandTypes, point.DeadbandType ?? "None");
        if (deadband == null)
        {
            error($"{at}.DeadbandType", $"'{Printable(point.DeadbandType)}' is not one of {string.Join(", ", DeadbandTypes)}");
            return;
        }
        if (point.DeadbandType != null) point.DeadbandType = deadband;
        if (deadband != "None")
        {
            if (point.DeadbandValue is not { } value || !double.IsFinite(value) || value < 0) error($"{at}.DeadbandValue", "must be a finite number >= 0 for an Absolute or Percent deadband");
            else if (deadband == "Percent" && value > 100) error($"{at}.DeadbandValue", "must be 0..100 for a Percent deadband");
        }
    }

    private static void CheckModbus(PlcDriverConfig driver, Action<string, string> error)
    {
        try { ModbusTcpPlcDriver.ParseEndpoint(driver.Endpoint); }
        catch (ArgumentException ex) { error(nameof(driver.Endpoint), ex.Message); }

        var options = driver.Modbus ??= new ModbusDriverOptions();
        if (options.UnitId is < 0 or > 255) error("Modbus.UnitId", $"{options.UnitId} is outside 0..255");
        if (options.PollIntervalMs is < 50 or > 3_600_000) error("Modbus.PollIntervalMs", $"{options.PollIntervalMs} is outside 50..3600000");
        if (options.TimeoutMs is < 100 or > 60_000) error("Modbus.TimeoutMs", $"{options.TimeoutMs} is outside 100..60000");
        if (options.MaxRegistersPerRead is < 1 or > 125) error("Modbus.MaxRegistersPerRead", $"{options.MaxRegistersPerRead} is outside 1..125");
        if (options.MaxGap is < 0 or > 125) error("Modbus.MaxGap", $"{options.MaxGap} is outside 0..125");
    }

    private static void CheckAds(PlcDriverConfig driver, ref string? embeddedNetId, Action<string, string> error)
    {
        var endpoint = (driver.Endpoint ?? string.Empty).Trim();
        int colon = endpoint.LastIndexOf(':');
        string netId = colon > 0 ? endpoint[..colon] : endpoint;
        if (!IsAmsNetId(netId) || (colon > 0 && (!int.TryParse(endpoint[(colon + 1)..], out var port) || port is < 1 or > 65535)))
        {
            error(nameof(driver.Endpoint), $"'{Printable(driver.Endpoint)}' is not AmsNetId[:port] (e.g. 5.80.201.44.1.1:851)");
        }

        var options = driver.Ads ??= new AdsDriverOptions();
        string? routerMode = Canonical(AdsRouterModes, options.RouterMode);
        if (routerMode == null) error("Ads.RouterMode", $"'{Printable(options.RouterMode)}' is not one of {string.Join(", ", AdsRouterModes)}");
        else options.RouterMode = routerMode;
        string? readMode = Canonical(AdsReadModes, options.ReadMode);
        if (readMode == null) error("Ads.ReadMode", $"'{Printable(options.ReadMode)}' is not one of {string.Join(", ", AdsReadModes)}");
        else options.ReadMode = readMode;
        if (options.TimeoutMs is < 100 or > 60_000) error("Ads.TimeoutMs", $"{options.TimeoutMs} is outside 100..60000");
        if (options.BridgeInstance != null)
        {
            string bridge = options.BridgeInstance.Trim();
            if (bridge.Length == 0) options.BridgeInstance = null;
            else if (!IsAdsInstancePath(bridge)) error("Ads.BridgeInstance", $"'{Printable(options.BridgeInstance)}' is not the instance path of the bridge block (e.g. MAIN.fbBridge: identifiers joined by '.', no index or '^', at most 200 characters)");
            else options.BridgeInstance = bridge;
        }

        if (routerMode == "Embedded" && driver.Enabled)
        {
            var local = options.LocalAmsNetId?.Trim();
            if (local == null || !IsAmsNetId(local)) error("Ads.LocalAmsNetId", "is required for RouterMode Embedded (AMS Net ID of this host, e.g. 192.168.1.20.1.1)");
            else if (embeddedNetId != null && !string.Equals(embeddedNetId, local, StringComparison.OrdinalIgnoreCase)) error("Ads.LocalAmsNetId", $"differs from {embeddedNetId}; all embedded ADS drivers share one router");
            else embeddedNetId = local;
            if (string.IsNullOrWhiteSpace(options.RemoteHost) || options.RemoteHost.Length > 253 || HasControlCharacters(options.RemoteHost)) error("Ads.RemoteHost", "is required for RouterMode Embedded (IP address or host name of the PLC)");
        }
    }

    public static bool IsAmsNetId(string? text) =>
        text != null && AmsNetIdPattern().IsMatch(text) && text.Split('.').All(part => int.Parse(part, System.Globalization.CultureInfo.InvariantCulture) <= 255);

    private static string? Canonical(IReadOnlyList<string> allowed, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        return allowed.FirstOrDefault(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static bool HasControlCharacters(string text) => text.Any(char.IsControl);

    private static string Printable(string? text)
    {
        if (text == null) return "null";
        var cleaned = new string(text.Select(c => char.IsControl(c) ? '?' : c).ToArray());
        return cleaned.Length <= 80 ? cleaned : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(cleaned, 80) + "...";
    }
}
