namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Contracts.Security;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;

/// <summary>
/// MQTT transport of the OPC UA PubSub driver (MQTTnet, MQTT 3.1.1): one clean session per connection
/// with the configured credentials and, for <c>mqtts://</c>, TLS with the broker certificate checked
/// against <c>TrustedBrokerCertificatesPem</c> plus the agent's <c>TrustedCaCertificatesPem</c> (the
/// operating system's trust store when both are empty). It subscribes to the data and metadata topics at
/// QoS 0 and returns when the broker connection is lost.
/// </summary>
public sealed class MqttPubSubTransport : IOpcUaPubSubTransport
{
    private readonly PlcDriverConfig _config;
    private readonly OpcUaPubSubEndpoint _endpoint;
    private readonly string? _agentTrustedCaPem;
    private readonly ILogger _logger;
    private IMqttClient? _client;

    public MqttPubSubTransport(PlcDriverConfig config, OpcUaPubSubEndpoint endpoint, string? agentTrustedCaPem, ILogger logger)
    {
        _config = config;
        _endpoint = endpoint;
        _agentTrustedCaPem = agentTrustedCaPem;
        _logger = logger;
    }

    private OpcUaPubSubDriverOptions Options => _config.OpcUaPubSub ?? new OpcUaPubSubDriverOptions();

    /// <summary>The topics the driver subscribes to (data topic, then the metadata topic when it differs).</summary>
    public static IReadOnlyList<string> Topics(OpcUaPubSubDriverOptions options)
    {
        var topics = new List<string>();
        if (!string.IsNullOrWhiteSpace(options.Topic)) topics.Add(options.Topic.Trim());
        if (!string.IsNullOrWhiteSpace(options.MetaDataTopic) && !topics.Contains(options.MetaDataTopic.Trim(), StringComparer.Ordinal)) topics.Add(options.MetaDataTopic.Trim());
        return topics;
    }

    public async Task RunAsync(Action onConnected, Action<PubSubRawMessage> onMessage, CancellationToken cancellationToken)
    {
        var options = Options;
        var factory = new MqttClientFactory();
        var client = factory.CreateMqttClient();
        _client = client;
        var lost = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DisconnectedAsync += e =>
        {
            lost.TrySetResult(e.Exception?.Message ?? e.ReasonString ?? e.Reason.ToString());
            return Task.CompletedTask;
        };
        client.ApplicationMessageReceivedAsync += e =>
        {
            onMessage(ToRawMessage(e.ApplicationMessage.Payload, e.ApplicationMessage.Topic));
            return Task.CompletedTask;
        };

        var builder = factory.CreateClientOptionsBuilder()
            .WithTcpServer(_endpoint.Host, _endpoint.Port)
            .WithClientId(string.IsNullOrWhiteSpace(options.ClientId) ? $"heimdall-pubsub-{_config.Name}-{Guid.NewGuid().ToString("N")[..8]}" : options.ClientId.Trim())
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V311)
            .WithCleanSession()
            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
            .WithTimeout(TimeSpan.FromSeconds(10));
        if (!string.IsNullOrEmpty(options.UserName)) builder.WithCredentials(options.UserName, options.Password ?? string.Empty);

        X509Certificate2? clientCertificate = null;
        if (_endpoint.UseTls)
        {
            var trusted = TrustedCertificates(options.TrustedBrokerCertificatesPem, _agentTrustedCaPem);
            if (!string.IsNullOrWhiteSpace(options.ClientCertificatePath))
            {
                clientCertificate = X509CertificateLoader.LoadPkcs12FromFile(options.ClientCertificatePath, options.ClientCertificatePassword);
            }
            builder.WithTlsOptions(tls =>
            {
                tls.UseTls();
                tls.WithTargetHost(_endpoint.Host);
                tls.WithCertificateValidationHandler(e => ValidateBrokerCertificate(e.Certificate, e.Chain, e.SslPolicyErrors, trusted));
                if (clientCertificate != null) tls.WithClientCertificates(new[] { clientCertificate });
            });
        }

        try
        {
            var connected = await client.ConnectAsync(builder.Build(), cancellationToken).ConfigureAwait(false);
            if (connected.ResultCode != MqttClientConnectResultCode.Success)
            {
                throw new IOException($"the broker refused the connection: {connected.ResultCode} {connected.ReasonString}".TrimEnd());
            }

            var subscribe = factory.CreateSubscribeOptionsBuilder();
            var topics = Topics(options);
            foreach (var topic in topics) subscribe.WithTopicFilter(topic, MqttQualityOfServiceLevel.AtMostOnce);
            var result = await client.SubscribeAsync(subscribe.Build(), cancellationToken).ConfigureAwait(false);
            var refused = result.Items.Where(i => i.ResultCode > MqttClientSubscribeResultCode.GrantedQoS2).ToList();
            if (refused.Count > 0)
            {
                throw new IOException($"the broker refused the subscription to {string.Join(", ", refused.Select(r => $"'{r.TopicFilter.Topic}' ({r.ResultCode})"))}");
            }
            _logger.LogDebug("OPC UA PubSub driver {Driver} subscribed to {Topics}", _config.Name, string.Join(", ", topics));
            onConnected();

            string reason = await lost.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            throw new IOException($"broker connection lost: {reason}");
        }
        finally
        {
            await CloseAsync().ConfigureAwait(false);
            clientCertificate?.Dispose();
        }
    }

    /// <summary>
    /// The message for the driver. The payload is copied only when it is within
    /// <see cref="OpcUaPubSubPlcDriver.MaxMessageBytes"/>; a larger one is passed on as its length alone (a
    /// decode error), so an oversized message on the topic is not held in memory a second time.
    /// </summary>
    public static PubSubRawMessage ToRawMessage(ReadOnlySequence<byte> payload, string topic) =>
        payload.Length > OpcUaPubSubPlcDriver.MaxMessageBytes
            ? new PubSubRawMessage(Array.Empty<byte>(), topic, payload.Length)
            : new PubSubRawMessage(payload.ToArray(), topic);

    /// <summary>Certificates trusted for the broker: the driver's bundle plus the agent's CA bundle.</summary>
    public static X509Certificate2Collection TrustedCertificates(string? driverPem, string? agentPem)
    {
        var collection = new X509Certificate2Collection();
        foreach (var pem in new[] { driverPem, agentPem })
        {
            if (string.IsNullOrWhiteSpace(pem)) continue;
            foreach (var certificate in CertificateChainValidator.ParsePemBundle(pem)) collection.Add(certificate);
        }
        return collection;
    }

    /// <summary>
    /// Broker certificate check: the operating system's verdict when nothing is configured; otherwise the
    /// host name must match and the certificate must chain to (or be) one of <paramref name="trusted"/>.
    /// </summary>
    public static bool ValidateBrokerCertificate(X509Certificate? certificate, X509Chain? presentedChain, SslPolicyErrors errors, X509Certificate2Collection trusted)
    {
        if (certificate == null) return false;
        if (trusted.Count == 0) return errors == SslPolicyErrors.None;
        if ((errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.AddRange(trusted);
        if (presentedChain != null)
        {
            foreach (var element in presentedChain.ChainElements) chain.ChainPolicy.ExtraStore.Add(element.Certificate);
        }
        return chain.Build(leaf);
    }

    private async Task CloseAsync()
    {
        var client = Interlocked.Exchange(ref _client, null);
        if (client == null) return;
        try
        {
            if (client.IsConnected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await client.DisconnectAsync(new MqttClientDisconnectOptions(), timeout.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "MQTT disconnect of OPC UA PubSub driver {Driver} failed", _config.Name);
        }
        client.Dispose();
    }

    public async ValueTask DisposeAsync() => await CloseAsync().ConfigureAwait(false);
}
