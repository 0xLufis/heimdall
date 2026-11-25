namespace Heimdall.Agent.Daemon.Infrastructure;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Contracts.Security;

/// <summary>
/// Which certificate the agent accepts from its MQTT broker over TLS (review sweep-08: any certificate for the broker's
/// host name from any CA of <c>TrustedCaCertificatesPem</c> was accepted, and that bundle holds the Heimdall CA, which
/// issued server certificates for any host name to tenant IT administrators). In order:
/// <list type="number">
/// <item><see cref="BrokerTrustMode.Pinned"/>: <c>MqttTrustedBrokerCertificatesPem</c> is set: the broker certificate must
/// be, or chain to, one of those (a broker whose certificate an enterprise or public CA issued).</item>
/// <item><see cref="BrokerTrustMode.HeimdallCa"/>: the trust bundle marks the Heimdall CA (<see cref="TrustBundle"/>): the
/// certificate must be issued by it (the expected issuer; the backend no longer lets tenants obtain one for another
/// machine's or a platform host name).</item>
/// <item><see cref="BrokerTrustMode.UnpinnedBundle"/>: a bundle without the marks (before the backend's current bundle was
/// pushed): any CA of the bundle, as before. The agent logs it at every connect; the push, which arrives over this very
/// connection, switches it to the Heimdall CA check, so refusing here would cut off its own fix.</item>
/// <item><see cref="BrokerTrustMode.OperatingSystem"/>: no bundle: the operating system's trust store.</item>
/// </list>
/// The host name must match in every mode. The OPC UA PubSub transport (third-party plant brokers) keeps its own check.
/// </summary>
public sealed class MqttBrokerTrust
{
    private readonly X509Certificate2Collection _anchors;
    private readonly IReadOnlyList<TrustedCa> _cas;

    private MqttBrokerTrust(BrokerTrustMode mode, X509Certificate2Collection anchors, IReadOnlyList<TrustedCa> cas)
    {
        Mode = mode;
        _anchors = anchors;
        _cas = cas;
    }

    public BrokerTrustMode Mode { get; }

    /// <summary>Why the broker identity is not pinned (<see cref="BrokerTrustMode.UnpinnedBundle"/>), or null.</summary>
    public string? Warning => Mode == BrokerTrustMode.UnpinnedBundle
        ? "the MQTT broker certificate is accepted from any CA of TrustedCaCertificatesPem, because the trust bundle does not mark the Heimdall CA; push the backend's trust bundle to this agent (or set MqttTrustedBrokerCertificatesPem)"
        : null;

    /// <summary>The broker trust of <paramref name="config"/>. Throws <see cref="CryptographicException"/> for PEM that does not parse.</summary>
    public static MqttBrokerTrust For(AgentConfig config)
    {
        var pinned = CertificateChainValidator.ParsePemBundle(config.MqttTrustedBrokerCertificatesPem);
        if (pinned.Count > 0) return new MqttBrokerTrust(BrokerTrustMode.Pinned, new X509Certificate2Collection(pinned.ToArray()), Array.Empty<TrustedCa>());

        var cas = TrustBundle.Parse(config.TrustedCaCertificatesPem);
        if (cas.Count == 0) return new MqttBrokerTrust(BrokerTrustMode.OperatingSystem, new X509Certificate2Collection(), cas);
        var all = new X509Certificate2Collection(cas.Select(c => c.Certificate).ToArray());
        return TrustBundle.MarksHeimdallCas(cas)
            ? new MqttBrokerTrust(BrokerTrustMode.HeimdallCa, all, cas)
            : new MqttBrokerTrust(BrokerTrustMode.UnpinnedBundle, all, cas);
    }

    /// <summary>The TLS validation callback's answer for the broker's certificate.</summary>
    public bool Validate(X509Certificate? certificate, X509Chain? presentedChain, SslPolicyErrors errors)
    {
        if (certificate == null) return false;
        switch (Mode)
        {
            case BrokerTrustMode.OperatingSystem:
                return errors == SslPolicyErrors.None;
            case BrokerTrustMode.Pinned:
            case BrokerTrustMode.UnpinnedBundle:
                return OpcPubSub.MqttPubSubTransport.ValidateBrokerCertificate(certificate, presentedChain, errors, _anchors);
            default:
                if ((errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
                using (var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData()))
                {
                    var intermediates = presentedChain?.ChainElements.Select(e => e.Certificate)
                        .Where(c => !string.Equals(c.Thumbprint, leaf.Thumbprint, StringComparison.OrdinalIgnoreCase)).ToList();
                    var chain = CertificateChainValidator.Validate(leaf, _cas, intermediates);
                    // A Heimdall user certificate (client authentication and code signing) is no broker certificate,
                    // whatever its common name says.
                    return chain.IsValid && TrustSources.IsHeimdall(chain.IssuerSource) && AllowsServerAuthentication(leaf);
                }
        }
    }

    private static bool AllowsServerAuthentication(X509Certificate2 leaf) =>
        leaf.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is not { } usages
        || usages.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1");
}

/// <summary>See <see cref="MqttBrokerTrust"/>.</summary>
public enum BrokerTrustMode
{
    OperatingSystem,
    Pinned,
    HeimdallCa,
    UnpinnedBundle
}
