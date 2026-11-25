using System.Formats.Asn1;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>CRL and OCSP answers for Heimdall-issued certificates follow the registry's revocations.</summary>
public class CertificateRevocationTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public CertificateRevocationTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static (PkiService Pki, CertificateRevocationService Revocation, TestDbContextFactory Db) NewPki()
    {
        var db = TestSupport.NewFactory("crl");
        return (new PkiService(db, NullLogger<PkiService>.Instance), new CertificateRevocationService(db, NullLogger<CertificateRevocationService>.Instance), db);
    }

    private static async Task<X509Certificate2> IssueAsync(PkiService pki, string host) =>
        X509Certificate2.CreateFromPem((await pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", Hostname = host, MachineIdentifier = host }, "test")).CertificatePem);

    private static async Task RevokeAsync(TestDbContextFactory factory, string thumbprint, X509RevocationReason reason)
    {
        await using var db = factory.CreateDbContext();
        var record = await db.ClientCertificates.SingleAsync(c => c.Thumbprint == thumbprint);
        CertificateRevocationService.MarkRevoked(record, reason, DateTimeOffset.UtcNow);
        await db.SaveChangesAsync();
    }

    /// <summary>A DER OCSPRequest for <paramref name="leaf"/> issued by <paramref name="issuer"/> (SHA-1 CertID, like OpenSSL).</summary>
    private static byte[] OcspRequest(X509Certificate2 leaf, X509Certificate2 issuer)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        using (writer.PushSequence())
        {
            using (writer.PushSequence())
            {
                writer.WriteObjectIdentifier("1.3.14.3.2.26");
                writer.WriteNull();
            }
            writer.WriteOctetString(SHA1.HashData(issuer.SubjectName.RawData));
            writer.WriteOctetString(SHA1.HashData(issuer.PublicKey.EncodedKeyValue.RawData));
            writer.WriteIntegerUnsigned(leaf.GetSerialNumber().Reverse().ToArray());
        }
        return writer.Encode();
    }

    /// <summary>Response status and the certStatus tag of the first single response; verifies the CA signature.</summary>
    private static (int Status, int? CertStatusTag) ReadOcspResponse(byte[] der, X509Certificate2 issuer)
    {
        var response = new AsnReader(der, AsnEncodingRules.DER).ReadSequence();
        var status = (int)response.ReadEnumeratedValue<CertificateRevocationService.OcspResponseStatus>();
        if (!response.HasData) return (status, null);
        var bytes = response.ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 0)).ReadSequence();
        Assert.Equal("1.3.6.1.5.5.7.48.1.1", bytes.ReadObjectIdentifier());
        var basic = new AsnReader(bytes.ReadOctetString(), AsnEncodingRules.DER).ReadSequence();
        var tbsBytes = basic.PeekEncodedValue().ToArray();
        var tbs = basic.ReadSequence();
        basic.ReadSequence();
        var signature = basic.ReadBitString(out _);
        using var key = issuer.GetRSAPublicKey()!;
        Assert.True(key.VerifyData(tbsBytes, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        tbs.ReadEncodedValue();                       // responderID
        tbs.ReadGeneralizedTime();                    // producedAt
        var single = tbs.ReadSequence().ReadSequence();
        single.ReadSequence();                        // certID
        return (status, single.PeekTag().TagValue);
    }

    [Fact]
    public async Task Crl_ListsRevokedCertificatesOfTheActiveCa()
    {
        var (pki, revocation, db) = NewPki();
        var good = await IssueAsync(pki, "PC-GOOD");
        var bad = await IssueAsync(pki, "PC-BAD");
        await RevokeAsync(db, bad.Thumbprint, X509RevocationReason.KeyCompromise);

        var crlDer = await revocation.GetCrlAsync();
        Assert.NotNull(crlDer);
        CertificateRevocationListBuilder.Load(crlDer!, out var crlNumber);
        Assert.True(crlNumber > 0);
        Assert.NotEqual(good.SerialNumber, bad.SerialNumber);
        var reader = new AsnReader(crlDer!, AsnEncodingRules.DER).ReadSequence().ReadSequence();
        reader.ReadInteger();                         // version
        reader.ReadSequence();                        // signature algorithm
        reader.ReadEncodedValue();                    // issuer
        reader.ReadUtcTime();                         // thisUpdate
        reader.ReadUtcTime();                         // nextUpdate
        var entries = reader.ReadSequence();
        var serials = new List<string>();
        while (entries.HasData) serials.Add(Convert.ToHexString(entries.ReadSequence().ReadIntegerBytes().Span).TrimStart('0'));
        Assert.Equal(new[] { bad.SerialNumber.TrimStart('0') }, serials);
        Assert.Null(await revocation.GetCrlAsync("not-a-thumbprint"));
    }

    [Fact]
    public async Task Ocsp_AnswersGoodRevokedAndUnknown_SignedByTheCa()
    {
        var (pki, revocation, db) = NewPki();
        var good = await IssueAsync(pki, "PC-OK");
        var bad = await IssueAsync(pki, "PC-REVOKED");
        var ca = X509Certificate2.CreateFromPem((await pki.EnsureHeimdallCaAsync()).RawPem!);

        Assert.Equal((0, 0), ReadOcspResponse(await revocation.RespondAsync(OcspRequest(good, ca)), ca));
        Assert.Equal((0, 0), ReadOcspResponse(await revocation.RespondAsync(OcspRequest(bad, ca)), ca));

        await RevokeAsync(db, bad.Thumbprint, X509RevocationReason.Superseded);
        Assert.Equal((0, 1), ReadOcspResponse(await revocation.RespondAsync(OcspRequest(bad, ca)), ca));

        // A certificate the registry does not know (here: a self-signed one with the same issuer hashes) is unknown.
        await using (var ctx = db.CreateDbContext())
        {
            ctx.ClientCertificates.Remove(await ctx.ClientCertificates.SingleAsync(c => c.Thumbprint == good.Thumbprint));
            await ctx.SaveChangesAsync();
        }
        Assert.Equal((0, 2), ReadOcspResponse(await revocation.RespondAsync(OcspRequest(good, ca)), ca));

        // Another issuer is not ours to answer for; garbage is malformed.
        using var otherKey = RSA.Create(2048);
        using var other = new CertificateRequest("CN=Other CA", otherKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        Assert.Equal((6, null), ReadOcspResponse(await revocation.RespondAsync(OcspRequest(good, other)), ca));
        Assert.Equal((1, null), ReadOcspResponse(await revocation.RespondAsync(new byte[] { 1, 2, 3 }), ca));
    }

    [Fact]
    public async Task Endpoints_AreAnonymous_AndRevokeRecordsTheReason()
    {
        var pki = _factory.Services.CreateScope().ServiceProvider.GetRequiredService<PkiService>();
        var leaf = await IssueAsync(pki, "PC-HTTP-" + Guid.NewGuid().ToString("N")[..6]);
        var ca = X509Certificate2.CreateFromPem((await pki.EnsureHeimdallCaAsync()).RawPem!);
        var client = _factory.CreateClient();

        Guid id;
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            id = (await db.ClientCertificates.SingleAsync(c => c.Thumbprint == leaf.Thumbprint)).Id;
        }
        var revoke = await client.PostAsync($"/api/v1/certificatemanagement/{id}/revoke",
            new StringContent("{\"reason\":\"keyCompromise\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            var record = await db.ClientCertificates.SingleAsync(c => c.Id == id);
            Assert.Equal("KeyCompromise", record.RevocationReason);
            Assert.NotNull(record.RevokedAt);
        }

        var crl = await client.GetAsync("/api/v1/certificatemanagement/crl");
        Assert.Equal(HttpStatusCode.OK, crl.StatusCode);
        Assert.Equal(CertificateRevocationService.CrlContentType, crl.Content.Headers.ContentType!.MediaType);
        Assert.StartsWith("-----BEGIN X509 CRL-----", await client.GetStringAsync("/api/v1/certificatemanagement/crl?format=pem"));

        var post = new ByteArrayContent(OcspRequest(leaf, ca));
        post.Headers.ContentType = new MediaTypeHeaderValue(CertificateRevocationService.OcspRequestContentType);
        var ocsp = await client.PostAsync("/api/v1/certificatemanagement/ocsp", post);
        Assert.Equal(HttpStatusCode.OK, ocsp.StatusCode);
        Assert.Equal((0, 1), ReadOcspResponse(await ocsp.Content.ReadAsByteArrayAsync(), ca));

        var get = await client.GetAsync("/api/v1/certificatemanagement/ocsp/" + Uri.EscapeDataString(Convert.ToBase64String(OcspRequest(leaf, ca))));
        Assert.Equal((0, 1), ReadOcspResponse(await get.Content.ReadAsByteArrayAsync(), ca));
    }

    [Fact]
    public void DistributionExtensions_OnlyWithAPublicUrl()
    {
        Assert.Empty(CertificateRevocationService.DistributionExtensions(null, "AB"));
        var extensions = CertificateRevocationService.DistributionExtensions("https://heimdall.plant.local/", "AB").ToList();
        Assert.Equal(new[] { "2.5.29.31", "1.3.6.1.5.5.7.1.1" }, extensions.Select(e => e.Oid!.Value));
        var aia = Assert.IsType<X509AuthorityInformationAccessExtension>(extensions[1]);
        Assert.Equal("https://heimdall.plant.local/api/v1/certificatemanagement/ocsp", aia.EnumerateOcspUris().Single());
    }
}
