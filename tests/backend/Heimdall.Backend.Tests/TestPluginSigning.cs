using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Heimdall.Agent.Daemon;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Security;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Double-signs plugin bundles for tests that install plugins: a test CA standing in for the Heimdall CA, a user
/// certificate (the engineer's signature) and the server's countersigning certificate (SAN machine id
/// <c>heimdall-server</c>). Plugin dev mode (unsigned plugins) exists only in dev builds, so tests that are not about
/// dev mode install signed plugins and hold in release builds as well.
/// </summary>
internal static class TestPluginSigning
{
    private sealed record Material(X509Certificate2 Ca, X509Certificate2 User, X509Certificate2 Server, string TrustBundlePem);

    private static readonly Lazy<Material> Certificates = new(Create);

    /// <summary>The agent trust bundle that verifies <see cref="Sign"/>ed bundles (the test CA, marked as a Heimdall CA).</summary>
    public static string TrustBundlePem => Certificates.Value.TrustBundlePem;

    /// <summary>Gives <paramref name="config"/> the trust bundle and returns it.</summary>
    public static AgentConfig Trusting(this AgentConfig config)
    {
        config.TrustedCaCertificatesPem = TrustBundlePem;
        return config;
    }

    /// <summary>The bundle with its manifest and files packaged, signed by the test user and countersigned by the test server.</summary>
    public static PluginPackageBundle Sign(PluginPackageBundle bundle)
    {
        var material = Certificates.Value;
        byte[] package = JsonSerializer.SerializeToUtf8Bytes(new PluginPackageFile
        {
            Manifest = bundle.Manifest,
            Files = new Dictionary<string, string>(bundle.Files)
        });
        string sha = PluginSignatures.Sha256Hex(package);
        var user = PluginSignatures.Sign(material.User, material.User.ExportCertificatePem(), SHA256.HashData(package), sha, PluginSignatures.UserFormat);
        var server = PluginSignatures.Sign(material.Server, material.Server.ExportCertificatePem(),
            PluginSignatures.CountersignedHash(sha, user.Signature), sha, PluginSignatures.ServerFormat);
        return bundle with { PayloadBase64 = Convert.ToBase64String(package), UserSignature = user, ServerSignature = server };
    }

    private static Material Create()
    {
        var now = DateTimeOffset.UtcNow;
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Heimdall Test Plugin CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        caRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caRequest.PublicKey, false));
        var ca = caRequest.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));

        X509Certificate2 Leaf(string subject, Action<SubjectAlternativeNameBuilder> san, string eku)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            san(names);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(eku) }, false));
            request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F;
            using var cert = request.Create(ca, now.AddDays(-1), now.AddYears(2), serial);
            return cert.CopyWithPrivateKey(key);
        }

        var user = Leaf("CN=Test Engineer", s => s.AddUserPrincipalName("engineer@test.local"), "1.3.6.1.5.5.7.3.3");
        var server = Leaf("CN=heimdall-server", s => s.AddUri(new Uri(CertificateIdentity.MachineUri(PluginSignatures.ServerMachineIdentifier))), "1.3.6.1.5.5.7.3.3");
        return new Material(ca, user, server, TrustBundle.Format(new[] { new TrustedCa(ca, TrustSources.HeimdallSelfSigned) }));
    }
}
