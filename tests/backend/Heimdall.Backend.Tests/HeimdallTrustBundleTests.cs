using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ExtensionRegistry = Heimdall.Agent.Daemon.Extensions.ExtensionRegistry;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review finding sweep-02 (agent part): the agent accepted as the plugin countersigner a certificate with the
/// heimdall-server identity from any CA of its trust bundle, because it could not tell which entry is Heimdall's CA. The
/// backend now writes each CA's source into the bundle (a <c>Heimdall-Trust-Source</c> line before every certificate),
/// and the agent requires a Heimdall CA to have issued the countersigner.
/// </summary>
public class HeimdallTrustBundleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_trust_bundle_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirectory.TryDelete(_root);

    private static readonly Lazy<(X509Certificate2 Heimdall, X509Certificate2 Ad, X509Certificate2 Engineer)> Cas = new(() =>
    {
        var heimdall = PkiTrustAndMappingTests.MakeCa("CN=Heimdall Project Industrial Root CA");
        var ad = PkiTrustAndMappingTests.MakeCa("CN=Factory AD Issuing CA");
        var engineer = PkiTrustAndMappingTests.MakeLeaf(heimdall, "CN=Jane Doe", s => s.AddUserPrincipalName("jane@factory.corp"));
        return (heimdall, ad, engineer);
    });

    private static string Bundle(string heimdallSource = TrustSources.HeimdallSelfSigned) => TrustBundle.Format(new[]
    {
        new TrustedCa(Cas.Value.Heimdall, heimdallSource),
        new TrustedCa(Cas.Value.Ad, TrustSources.ActiveDirectory)
    });

    private static X509Certificate2 Countersigner(X509Certificate2 issuer) => PkiTrustAndMappingTests.MakeLeaf(issuer, "CN=heimdall-server",
        s => s.AddUri(new Uri(CertificateIdentity.MachineUri(PluginSignatures.ServerMachineIdentifier))));

    private static PluginPackageBundle Signed(X509Certificate2 countersigner, string id = "spindle-monitor")
    {
        var manifest = new PluginManifest { PluginId = id, Name = "Spindle", Version = "1.0.0", Entrypoint = "main.py" };
        var files = new Dictionary<string, string> { ["main.py"] = "print('ok')" };
        byte[] package = JsonSerializer.SerializeToUtf8Bytes(new PluginPackageFile { Manifest = manifest, Files = files });
        string sha = PluginSignatures.Sha256Hex(package);
        var user = PluginSignatures.Sign(Cas.Value.Engineer, Cas.Value.Engineer.ExportCertificatePem(), SHA256.HashData(package), sha, PluginSignatures.UserFormat);
        var server = PluginSignatures.Sign(countersigner, countersigner.ExportCertificatePem(), PluginSignatures.CountersignedHash(sha, user.Signature), sha, PluginSignatures.ServerFormat);
        return new PluginPackageBundle { Manifest = manifest, Files = files, PayloadBase64 = Convert.ToBase64String(package), UserSignature = user, ServerSignature = server };
    }

    private PluginManager Agent(string trustedPem, IPluginStore? store = null)
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Production", TrustedCaCertificatesPem = trustedPem, SandboxesDirectory = Path.Combine(_root, "sb") });
        return new PluginManager(config, TestPlugins.UnconfinedSandbox(config), new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, store);
    }

    [Fact]
    public void TheBundle_NamesEachCasSource_AndPemReadersThatIgnoreTheLinesReadTheSameCertificates()
    {
        string bundle = Bundle();
        Assert.Contains($"{TrustBundle.SourceLabel}: heimdall-self-signed\n-----BEGIN CERTIFICATE-----", bundle);
        Assert.Contains($"{TrustBundle.SourceLabel}: ad\n-----BEGIN CERTIFICATE-----", bundle);

        var parsed = TrustBundle.Parse(bundle.Replace("\n", "\r\n"));
        Assert.Equal(new[] { (Cas.Value.Heimdall.Thumbprint, TrustSources.HeimdallSelfSigned), (Cas.Value.Ad.Thumbprint, TrustSources.ActiveDirectory) },
            parsed.Select(c => (c.Certificate.Thumbprint, c.Source)));
        Assert.True(TrustBundle.MarksHeimdallCas(parsed));

        // What older agents and the other readers of TrustedCaCertificatesPem use.
        Assert.Equal(new[] { Cas.Value.Heimdall.Thumbprint, Cas.Value.Ad.Thumbprint }, CertificateChainValidator.ParsePemBundle(bundle).Select(c => c.Thumbprint));

        // A plain bundle (hand-made, or written before the marks) has no Heimdall CA; unknown sources count as imported.
        string plain = Cas.Value.Heimdall.ExportCertificatePem() + "\n" + Cas.Value.Ad.ExportCertificatePem();
        Assert.All(TrustBundle.Parse(plain), c => Assert.Equal(TrustSources.Imported, c.Source));
        Assert.False(TrustBundle.MarksHeimdallCas(TrustBundle.Parse(plain)));
        Assert.Equal(TrustSources.Imported, TrustBundle.Parse($"{TrustBundle.SourceLabel}: root-of-all\n" + Cas.Value.Ad.ExportCertificatePem()).Single().Source);
    }

    [Fact]
    public async Task TheBackendsBundle_CarriesTheSources_AndAnEndpointManagerCannotChangeThem()
    {
        var (pki, _) = PkiTrustAndMappingTests.NewPki();
        await pki.CreateSelfSignedRootAsync("admin@test");
        await pki.ImportTrustedCasAsync(Cas.Value.Ad.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test");
        string backend = await pki.GetTrustBundlePemAsync();
        var parsed = TrustBundle.Parse(backend);
        Assert.Equal(1, parsed.Count(c => c.Source == TrustSources.HeimdallSelfSigned));
        Assert.Equal(1, parsed.Count(c => c.Source == TrustSources.ActiveDirectory));

        // The web app's "Load Heimdall bundle" sends exactly this: an endpoint manager may.
        Assert.Empty(AgentConfigUpdatePolicy.RestrictedKeys(new JsonObject { ["TrustedCaCertificatesPem"] = backend.Replace("\n", "\r\n") }, backend));
        // The same certificates with the AD CA passed off as Heimdall's, or without the marks: system administration only.
        string relabelled = TrustBundle.Format(parsed.Select(c => new TrustedCa(c.Certificate, TrustSources.HeimdallSelfSigned)));
        string unmarked = string.Concat(parsed.Select(c => c.Certificate.ExportCertificatePem() + "\n"));
        Assert.Equal(new[] { "TrustedCaCertificatesPem" }, AgentConfigUpdatePolicy.RestrictedKeys(new JsonObject { ["TrustedCaCertificatesPem"] = relabelled }, backend));
        Assert.Equal(new[] { "TrustedCaCertificatesPem" }, AgentConfigUpdatePolicy.RestrictedKeys(new JsonObject { ["TrustedCaCertificatesPem"] = unmarked }, backend));
    }

    [Fact]
    public async Task ACountersignerFromAnotherCaOfTheBundle_IsRefused_OneFromTheHeimdallCaIsInstalled()
    {
        using var adServer = Countersigner(Cas.Value.Ad);
        var forged = await Agent(Bundle()).InstallPluginAsync(Signed(adServer));
        Assert.False(forged.Success);
        Assert.Equal(ErrorCode.PluginSignatureInvalid, forged.ErrorCode);
        Assert.Contains("Heimdall-issued server certificate", forged.Message);

        using var heimdallServer = Countersigner(Cas.Value.Heimdall);
        var genuine = await Agent(Bundle()).InstallPluginAsync(Signed(heimdallServer));
        Assert.True(genuine.Success, genuine.Message);
        // A Heimdall CA subordinate to an enterprise CA counts as Heimdall's as well.
        Assert.True((await Agent(Bundle(TrustSources.HeimdallSubordinate)).InstallPluginAsync(Signed(heimdallServer))).Success);
    }

    [Fact]
    public async Task WithoutTheMarks_NewPluginsAreRefused_InstalledOnesStillLoad_UntilTheBundleIsPushed()
    {
        string plain = Cas.Value.Heimdall.ExportCertificatePem() + "\n" + Cas.Value.Ad.ExportCertificatePem() + "\n";
        using var heimdallServer = Countersigner(Cas.Value.Heimdall);

        var refused = await Agent(plain).InstallPluginAsync(Signed(heimdallServer));
        Assert.False(refused.Success);
        Assert.Contains("push the backend's trust bundle", refused.Message);

        // Installed while the agent had the marked bundle; the agent is then started with a bundle without the marks.
        string storeDir = Path.Combine(_root, "store");
        Assert.True((await Agent(Bundle(), new FilePluginStore(storeDir)).InstallPluginAsync(Signed(heimdallServer))).Success);
        Assert.NotNull(Agent(plain, new FilePluginStore(storeDir)).Find("spindle-monitor"));
        // With the marks, a stored plugin whose countersigner another CA issued is not loaded.
        using var adServer = Countersigner(Cas.Value.Ad);
        new FilePluginStore(storeDir).Save(new StoredPlugin("forged", Signed(adServer, "forged"), null, DateTimeOffset.UtcNow));
        Assert.Null(Agent(Bundle(), new FilePluginStore(storeDir)).Find("forged"));
        Assert.NotNull(Agent(Bundle(), new FilePluginStore(storeDir)).Find("spindle-monitor"));
    }
}
