namespace Heimdall.Agent.Daemon.Infrastructure.Opc;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging;
using global::Opc.Ua;
using global::Opc.Ua.Client;

/// <summary>
/// OPC UA client driver on the OPC Foundation .NET Standard stack. Per connection it selects the
/// server endpoint with the configured security policy and mode, opens a session (anonymous or user
/// name), reads every configured node once, then creates one subscription with a monitored item per
/// node (sampling interval, queue size 1, optional absolute / percent deadband). A failed keep-alive
/// ends the session; <see cref="PlcDriverBase"/> reconnects with back-off and re-creates the
/// subscription. Nodes the server rejects, at the read or as a monitored item, are reported in the
/// driver health and stay without value.
/// </summary>
public sealed class OpcUaPlcDriver : PlcDriverBase
{
    private readonly OpcUaClientApplication _application;
    private readonly string? _trustedCaPem;
    private ISession? _session;

    public OpcUaPlcDriver(PlcDriverConfig config, OpcUaClientApplication application, string? trustedCaPem, ILogger logger, TimeProvider? timeProvider = null)
        : base(config, logger, timeProvider)
    {
        _application = application;
        _trustedCaPem = trustedCaPem;
    }

    private OpcUaDriverOptions Options => Config.OpcUa ?? new OpcUaDriverOptions();

    protected override async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        var options = Options;
        var configuration = await _application.CreateConfigurationAsync(Config, _trustedCaPem, cancellationToken).ConfigureAwait(false);
        var endpoint = await SelectEndpointAsync(configuration, cancellationToken).ConfigureAwait(false);

        var identity = string.IsNullOrEmpty(options.UserName)
            ? new UserIdentity()
            : new UserIdentity(options.UserName, System.Text.Encoding.UTF8.GetBytes(options.Password ?? string.Empty));

        var factory = new DefaultSessionFactory(_application.Telemetry);
        // checkDomain: with Sign / SignAndEncrypt the server certificate must name the endpoint host
        // (OpcUaClientApplication waives it only for a certificate pinned in TrustedServerCertificatesPem).
        // Security None authenticates no server at all, so there is nothing to check.
        bool checkDomain = endpoint.Description.SecurityMode != MessageSecurityMode.None;
        var session = await factory.CreateAsync(configuration, endpoint, updateBeforeConnect: false, checkDomain,
            $"Heimdall {Config.Name}", (uint)options.SessionTimeoutMs, identity, null, cancellationToken).ConfigureAwait(false);
        _session = session;

        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.KeepAliveInterval = options.KeepAliveIntervalMs;
        session.KeepAlive += (_, e) =>
        {
            if (ServiceResult.IsBad(e.Status))
            {
                lost.TrySetException(new ServiceResultException(e.Status));
            }
        };
        MarkConnected();

        var points = ResolvePoints(session.NamespaceUris);
        if (points.Count > 0)
        {
            await ReadAllAsync(session, points, cancellationToken).ConfigureAwait(false);
            await SubscribeAsync(session, points, cancellationToken).ConfigureAwait(false);
        }

        using var registration = cancellationToken.Register(() => lost.TrySetCanceled(cancellationToken));
        await lost.Task.ConfigureAwait(false);
    }

    protected override async Task CloseSessionAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        if (session == null) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await session.CloseAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Closing the OPC UA session of {Driver} failed", Config.Name);
        }
        finally
        {
            session.Dispose();
        }
    }

    /// <summary>Picks the server endpoint matching the configured security policy and mode.</summary>
    private async Task<ConfiguredEndpoint> SelectEndpointAsync(ApplicationConfiguration configuration, CancellationToken cancellationToken)
    {
        var discoveryUrl = new Uri(Config.Endpoint);
        var endpointConfiguration = EndpointConfiguration.Create(configuration);
        endpointConfiguration.OperationTimeout = Math.Min(Options.OperationTimeoutMs, 15_000);

        EndpointDescriptionCollection endpoints;
        using (var client = await DiscoveryClient.CreateAsync(configuration, discoveryUrl, endpointConfiguration, DiagnosticsMasks.None, cancellationToken).ConfigureAwait(false))
        {
            endpoints = await client.GetEndpointsAsync(null, cancellationToken).ConfigureAwait(false);
        }

        var selected = SelectEndpoint(endpoints, discoveryUrl, Options.SecurityPolicy, Options.SecurityMode);
        return new ConfiguredEndpoint(null, selected, endpointConfiguration);
    }

    /// <summary>
    /// Chooses the endpoint for the configured policy and mode (opc.tcp preferred) and points it at the
    /// host the operator configured: servers often announce a host name the agent cannot resolve
    /// (container name, internal DNS).
    /// </summary>
    public static EndpointDescription SelectEndpoint(IEnumerable<EndpointDescription> endpoints, Uri discoveryUrl, string securityPolicy, string securityMode)
    {
        string policyUri = SecurityPolicyUri(securityPolicy);
        var mode = ParseSecurityMode(securityMode);
        var list = endpoints.ToList();
        var match = list
            .Where(e => e.SecurityPolicyUri == policyUri && e.SecurityMode == mode)
            .OrderByDescending(e => e.EndpointUrl?.StartsWith(Utils.UriSchemeOpcTcp, StringComparison.Ordinal) == true)
            .ThenByDescending(e => e.SecurityLevel)
            .FirstOrDefault();
        if (match == null)
        {
            var offered = string.Join(", ", list.Select(e => $"{SecurityPolicies.GetDisplayName(e.SecurityPolicyUri)}/{e.SecurityMode}").Distinct());
            throw new InvalidOperationException(
                $"the server offers no endpoint with security {securityPolicy}/{securityMode} (offered: {(offered.Length == 0 ? "none" : offered)})");
        }

        if (Uri.TryCreate(match.EndpointUrl, UriKind.Absolute, out var announced) &&
            !string.Equals(announced.DnsSafeHost, discoveryUrl.DnsSafeHost, StringComparison.OrdinalIgnoreCase))
        {
            var builder = new UriBuilder(announced) { Host = discoveryUrl.DnsSafeHost, Port = discoveryUrl.Port };
            match.EndpointUrl = builder.Uri.ToString();
        }
        return match;
    }

    public static string SecurityPolicyUri(string policy) => (policy ?? string.Empty).Trim() switch
    {
        var p when p.Equals("None", StringComparison.OrdinalIgnoreCase) => SecurityPolicies.None,
        var p when p.Equals("Basic256Sha256", StringComparison.OrdinalIgnoreCase) => SecurityPolicies.Basic256Sha256,
        var p when p.Equals("Aes128_Sha256_RsaOaep", StringComparison.OrdinalIgnoreCase) => SecurityPolicies.Aes128_Sha256_RsaOaep,
        var p when p.Equals("Aes256_Sha256_RsaPss", StringComparison.OrdinalIgnoreCase) => SecurityPolicies.Aes256_Sha256_RsaPss,
        _ => throw new ArgumentException($"unknown security policy '{policy}'")
    };

    public static MessageSecurityMode ParseSecurityMode(string mode) => (mode ?? string.Empty).Trim() switch
    {
        var m when m.Equals("None", StringComparison.OrdinalIgnoreCase) => MessageSecurityMode.None,
        var m when m.Equals("Sign", StringComparison.OrdinalIgnoreCase) => MessageSecurityMode.Sign,
        var m when m.Equals("SignAndEncrypt", StringComparison.OrdinalIgnoreCase) => MessageSecurityMode.SignAndEncrypt,
        _ => throw new ArgumentException($"unknown security mode '{mode}'")
    };

    /// <summary>Parses <c>ns=2;s=...</c>, <c>i=2258</c> and namespace-URI forms (<c>nsu=urn:...;s=...</c>).</summary>
    public static NodeId ParseNodeId(string address, NamespaceTable? namespaces)
    {
        var text = (address ?? string.Empty).Trim();
        if (text.StartsWith("nsu=", StringComparison.Ordinal))
        {
            var expanded = ExpandedNodeId.Parse(text);
            return namespaces != null ? ExpandedNodeId.ToNodeId(expanded, namespaces) ?? throw new ArgumentException($"namespace of '{text}' is unknown to the server")
                : throw new ArgumentException($"'{text}' needs the server's namespace table");
        }
        return NodeId.Parse(text);
    }

    /// <summary>
    /// The node id of every point, resolved against the server's namespace table. A point whose node id
    /// cannot be resolved (an <c>nsu=</c> namespace the server does not know: a typo, or a namespace a
    /// firmware update removed) is marked bad and recorded as an error, and is left out of the read and
    /// the subscription, so the other points keep flowing instead of the whole session failing.
    /// </summary>
    public List<(PlcPointConfig Point, NodeId NodeId)> ResolvePoints(NamespaceTable? namespaces)
    {
        var resolved = new List<(PlcPointConfig Point, NodeId NodeId)>(Config.Points.Count);
        foreach (var point in Config.Points)
        {
            try
            {
                resolved.Add((point, ParseNodeId(point.Address, namespaces)));
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or ServiceResultException)
            {
                StoreValue(point, null, false);
                RecordError($"node {point.Address} ({point.Field}): {ex.Message}");
                Logger.LogWarning("OPC UA driver {Driver}: node {Node} ({Field}) cannot be resolved: {Error}", Config.Name, point.Address, point.Field, ex.Message);
            }
        }
        return resolved;
    }

    private async Task ReadAllAsync(ISession session, List<(PlcPointConfig Point, NodeId NodeId)> points, CancellationToken cancellationToken)
    {
        var request = new ReadValueIdCollection(points.Select(p => new ReadValueId { NodeId = p.NodeId, AttributeId = Attributes.Value }));
        var response = await session.ReadAsync(null, 0, TimestampsToReturn.Source, request, cancellationToken).ConfigureAwait(false);
        for (int i = 0; i < points.Count && i < response.Results.Count; i++)
        {
            Apply(points[i].Point, response.Results[i]);
        }
    }

    private async Task SubscribeAsync(ISession session, List<(PlcPointConfig Point, NodeId NodeId)> points, CancellationToken cancellationToken)
    {
        int publishing = Options.PublishingIntervalMs ?? Config.PublishIntervalMs;
        var subscription = new Subscription(session.DefaultSubscription)
        {
            DisplayName = $"Heimdall {Config.Name}",
            PublishingEnabled = true,
            PublishingInterval = publishing,
            KeepAliveCount = 10,
            LifetimeCount = 100,
            MaxNotificationsPerPublish = 1000,
            TimestampsToReturn = TimestampsToReturn.Source
        };

        foreach (var (point, nodeId) in points)
        {
            var item = new MonitoredItem(subscription.DefaultItem)
            {
                DisplayName = point.Field,
                StartNodeId = nodeId,
                AttributeId = Attributes.Value,
                SamplingInterval = point.SamplingIntervalMs ?? Config.PublishIntervalMs,
                QueueSize = 1,
                DiscardOldest = true,
                Filter = CreateFilter(point),
                Handle = point
            };
            var captured = point;
            item.Notification += (monitoredItem, _) =>
            {
                foreach (var value in monitoredItem.DequeueValues()) Apply(captured, value);
            };
            subscription.AddItem(item);
        }

        session.AddSubscription(subscription);
        await subscription.CreateAsync(cancellationToken).ConfigureAwait(false);
        MarkUnmonitoredBad(subscription.MonitoredItems);
    }

    /// <summary>
    /// Marks the point of every monitored item the server did not create bad (no value) and records
    /// why. A node can be readable but not monitorable (a Percent deadband on a node without EURange,
    /// the server's limit of monitored items, an unsupported sampling setting); the value read at
    /// connect must not stay good for the whole session, because no notification will replace it.
    /// The point of an item is its <see cref="MonitoredItem.Handle"/>.
    /// </summary>
    /// <returns>The number of items the server did not create.</returns>
    public int MarkUnmonitoredBad(IEnumerable<MonitoredItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        int refused = 0;
        foreach (var item in items)
        {
            if (RefusalStatus(item.Created, item.Status.Error) is not { } status) continue;
            refused++;
            if (item.Handle is PlcPointConfig point) StoreValue(point, null, false);
            RecordError($"node {item.StartNodeId} ({item.DisplayName}) not monitored: {status}");
            Logger.LogWarning("OPC UA driver {Driver}: node {Node} ({Field}) could not be monitored: {Status}",
                Config.Name, item.StartNodeId, item.DisplayName, status);
        }
        return refused;
    }

    /// <summary>Why the server did not create a monitored item (its bad status, else "not created"); null when it did.</summary>
    public static string? RefusalStatus(bool created, ServiceResult? error)
    {
        if (error != null && StatusCode.IsBad(error.StatusCode)) return error.StatusCode.ToString();
        return created ? null : "not created";
    }

    /// <summary>Data change filter for the point's deadband, or null (server default: status and value).</summary>
    public static DataChangeFilter? CreateFilter(PlcPointConfig point)
    {
        var type = (point.DeadbandType ?? "None").Trim();
        if (type.Equals("None", StringComparison.OrdinalIgnoreCase) || point.DeadbandValue is not { } value) return null;
        return new DataChangeFilter
        {
            Trigger = DataChangeTrigger.StatusValue,
            DeadbandType = (uint)(type.Equals("Percent", StringComparison.OrdinalIgnoreCase) ? DeadbandType.Percent : DeadbandType.Absolute),
            DeadbandValue = value
        };
    }

    private void Apply(PlcPointConfig point, DataValue value)
    {
        bool good = StatusCode.IsGood(value.StatusCode);
        DateTimeOffset? timestamp = value.SourceTimestamp != DateTime.MinValue
            ? new DateTimeOffset(DateTime.SpecifyKind(value.SourceTimestamp, DateTimeKind.Utc))
            : null;
        if (!good)
        {
            StoreValue(point, null, false, timestamp);
            RecordError($"node {point.Address} ({point.Field}): {value.StatusCode}");
            return;
        }
        if (!OpcUaValueConverter.TryToPlain(value.Value, out var plain))
        {
            // A structure (ExtensionObject) or a deeper array: no value rather than its type name.
            StoreValue(point, null, false, timestamp);
            RecordError($"node {point.Address} ({point.Field}): structure not supported");
            return;
        }
        StoreValue(point, plain, plain != null, timestamp);
    }
}
