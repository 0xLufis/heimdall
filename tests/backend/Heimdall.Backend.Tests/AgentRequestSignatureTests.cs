using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Device proof on the agent HTTP endpoints (<see cref="DeviceRequestSignature"/>) through the real pipeline: a request
/// signed with the device certificate's key is admitted as the certificate's device, whatever the body claims; a wrong
/// key, a replayed nonce, a stale timestamp, a tampered body, a revoked certificate or another device's certificate are
/// refused; the shared key is refused for a pinned device and, in <c>CertificateOnly</c>, for everyone.
/// </summary>
public sealed class AgentRequestSignatureTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AgentKey = "signature-test-agent-key-0123456789";
    private const string CrashPath = "/api/v1/DiagnosticSnapshot/crash-telemetry";
    private const string RecipePath = "/api/v1/DiagnosticSnapshot/recipe-changed";
    private readonly CustomWebApplicationFactory _factory;

    public AgentRequestSignatureTests(CustomWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Heimdall.Backend.Api.Program> Host(string mode = "CertificateOrSharedKey") => _factory.WithWebHostBuilder(b => b
        .UseSetting(AgentCredentials.KeyEnvironmentVariable, AgentKey)
        .UseSetting(MqttDeviceAuthenticationSettings.ModeVariable, mode));

    /// <summary>A client PC with a device certificate of the host's Heimdall CA, with the key.</summary>
    private static async Task<X509Certificate2> DeviceAsync(IServiceProvider services, string machineIdentifier, string? organization = "org-sig")
    {
        await using (var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.ClientPcs.Add(new ClientPc
            {
                Id = Guid.NewGuid(),
                Name = machineIdentifier,
                Hostname = "ipc-" + machineIdentifier.ToLowerInvariant(),
                MachineIdentifier = machineIdentifier,
                MacAddress = "02:00:00:00:" + RandomNumberGenerator.GetHexString(2) + ":03",
                OrganizationId = organization
            });
            await db.SaveChangesAsync();
        }
        using var scope = services.CreateScope();
        var pki = scope.ServiceProvider.GetRequiredService<PkiService>();
        using var key = RSA.Create(2048);
        var csr = new CertificateRequest("CN=" + machineIdentifier, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequestPem();
        var issued = await pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", MachineIdentifier = machineIdentifier, CsrPem = csr }, "test");
        using var leaf = X509Certificate2.CreateFromPem(issued.CertificatePem);
        using var withKey = leaf.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
    }

    private static byte[] CrashBody(string machineIdentifier) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        machineIdentifier,
        hostname = "ipc",
        timestampUtc = DateTimeOffset.UtcNow.AddMinutes(-1),
        exitCode = 1,
        reason = "test"
    });

    private static HttpRequestMessage Signed(string path, byte[] body, X509Certificate2? signer, DateTimeOffset? at = null, byte[]? signedBody = null,
        X509Certificate2? presented = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(body) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (signer == null) return request;
        var headers = DeviceRequestSignature.Sign(signer, "POST", new Uri("http://backend.test" + path), signedBody ?? body, at ?? DateTimeOffset.UtcNow);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        if (presented != null)
        {
            request.Headers.Remove(DeviceRequestSignature.CertificateHeader);
            request.Headers.Add(DeviceRequestSignature.CertificateHeader, Convert.ToBase64String(presented.RawData));
        }
        return request;
    }

    private static HttpRequestMessage Keyed(string path, byte[] body)
    {
        var request = Signed(path, body, signer: null);
        request.Headers.Add(AgentCredentials.HttpHeaderName, AgentKey);
        return request;
    }

    private static async Task<List<string>> StoredCrashDevicesAsync(IServiceProvider services)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        return await db.AgentCrashReports.IgnoreQueryFilters().Select(r => r.MachineIdentifier).ToListAsync();
    }

    [Fact]
    public void Signature_CoversMethodPathTimestampNonceAndBody_AndThePathFromApiOn()
    {
        Assert.Equal("/api/v1/x?a=1", DeviceRequestSignature.CanonicalPath("/heimdall/api/v1/x", "?a=1"));
        Assert.Equal("/api/v1/x", DeviceRequestSignature.CanonicalPath("/api/v1/x", ""));
        var text = DeviceRequestSignature.StringToSign("post", "/api/v1/x", 1700000000, "nonce-nonce-nonce", Encoding.UTF8.GetBytes("{}"));
        Assert.Equal("HEIMDALL-DEVICE-SIGNATURE-V1\nPOST\n/api/v1/x\n1700000000\nnonce-nonce-nonce\n" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("{}"))).ToLowerInvariant(), text);
    }

    [Fact]
    public async Task SignedCall_IsAdmittedAsTheCertificatesDevice_AndEveryForgeryIsRefused()
    {
        await using var host = Host();
        var client = host.CreateClient();
        using var device = await DeviceAsync(host.Services, "HW-SIG-A");
        using var other = await DeviceAsync(host.Services, "HW-SIG-B");

        // Valid: stored for the certificate's device; an empty body identifier takes it too.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-A"), device))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Signed(CrashPath, CrashBody(""), device))).StatusCode);
        Assert.Equal(new[] { "HW-SIG-A", "HW-SIG-A" }, await StoredCrashDevicesAsync(host.Services));

        // The body claims another device than the certificate: 403.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-B"), device))).StatusCode);
        // Signed with another key than the presented certificate's (B's key, A's certificate).
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-A"), other, presented: device))).StatusCode);
        // Stale timestamp, and one from the future.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-A"), device, DateTimeOffset.UtcNow.AddMinutes(-10)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-A"), device, DateTimeOffset.UtcNow.AddMinutes(10)))).StatusCode);
        // Body changed after signing.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-A"), device, signedBody: CrashBody("HW-SIG-A-x")))).StatusCode);
        // Signed for another path.
        var moved = Signed(RecipePath, CrashBody("HW-SIG-A"), device);
        moved.RequestUri = new Uri(CrashPath, UriKind.Relative);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(moved)).StatusCode);
        // Replayed: the very same request a second time.
        var original = Signed(CrashPath, CrashBody("HW-SIG-A"), device);
        var replay = new HttpRequestMessage(HttpMethod.Post, CrashPath) { Content = new ByteArrayContent(CrashBody("HW-SIG-A")) };
        replay.Content.Headers.ContentType = original.Content!.Headers.ContentType;
        foreach (var header in original.Headers) replay.Headers.Add(header.Key, header.Value);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(original)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(replay)).StatusCode);
        // Incomplete: a signature header without the others is refused, not treated as unsigned.
        var partial = Keyed(CrashPath, CrashBody("HW-SIG-B"));
        partial.Headers.Add(DeviceRequestSignature.NonceHeader, "abcdefghijklmnopqrstuv");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(partial)).StatusCode);

        Assert.Equal(3, (await StoredCrashDevicesAsync(host.Services)).Count);
    }

    [Fact]
    public async Task RevokedCertificate_IsRefused()
    {
        await using var host = Host();
        using var device = await DeviceAsync(host.Services, "HW-SIG-R");
        await using (var db = await host.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            (await db.ClientCertificates.SingleAsync(c => c.Thumbprint == device.Thumbprint)).Status = "Revoked";
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().SendAsync(Signed(CrashPath, CrashBody("HW-SIG-R"), device))).StatusCode);
        Assert.Empty(await StoredCrashDevicesAsync(host.Services));
    }

    [Fact]
    public async Task SharedKey_StillWorksForAnUnpinnedDevice_ButNotForAPinnedOne()
    {
        await using var host = Host();
        var client = host.CreateClient();
        await DeviceAsync(host.Services, "HW-SIG-OLD");
        using var pinned = await DeviceAsync(host.Services, "HW-SIG-PIN");
        await host.Services.GetRequiredService<IMqttDeviceAuthenticator>().PinAsync("HW-SIG-PIN", pinned.Thumbprint);

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Keyed(CrashPath, CrashBody("HW-SIG-OLD")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Keyed(CrashPath, CrashBody("HW-SIG-PIN")))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Keyed(RecipePath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            machineIdentifier = "HW-SIG-PIN",
            fileName = "r.csv",
            changeType = "Changed",
            checksumSha256 = new string('a', 64)
        })))).StatusCode);
        // The pinned device signs instead.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-PIN"), pinned))).StatusCode);
        Assert.Equal(new[] { "HW-SIG-OLD", "HW-SIG-PIN" }, (await StoredCrashDevicesAsync(host.Services)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task CertificateOnly_RefusesTheSharedKey_AndAdmitsSignedCalls()
    {
        await using var host = Host("CertificateOnly");
        var client = host.CreateClient();
        using var device = await DeviceAsync(host.Services, "HW-SIG-CO");

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Keyed(CrashPath, CrashBody("HW-SIG-CO")))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Signed(CrashPath, CrashBody("HW-SIG-CO"), device))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Signed(RecipePath, JsonSerializer.SerializeToUtf8Bytes(new
        {
            machineIdentifier = "HW-SIG-CO",
            fileName = "r.csv",
            changeType = "Changed",
            checksumSha256 = new string('a', 64)
        }), device))).StatusCode);
    }

    [Fact]
    public async Task AgentCredentials_SignWithTheStoredDeviceCertificate_AndTheBackendAcceptsIt()
    {
        await using var host = Host();
        var client = host.CreateClient();
        await using (var db = await host.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
        {
            db.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "HW-SIG-AGENT", Hostname = "ipc-agent", MachineIdentifier = "HW-SIG-AGENT", MacAddress = "02:00:00:00:44:01" });
            await db.SaveChangesAsync();
        }
        string state = Path.Combine(Path.GetTempPath(), "heimdall_sig_agent_" + Guid.NewGuid().ToString("N"));
        try
        {
            // The agent's own key and request; the certificate issued for it arrives as MqttClientCertificatePem.
            var store = new Heimdall.Agent.Daemon.Infrastructure.MqttDeviceCertificateStore(state, () => "HW-SIG-AGENT", Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
            var agentConfig = new Heimdall.Agent.Daemon.AgentConfig { AuthType = "NoAuth" };
            var config = new Heimdall.Agent.Daemon.ConfigurationService(Microsoft.Extensions.Logging.Abstractions.NullLogger<Heimdall.Agent.Daemon.ConfigurationService>.Instance, agentConfig);
            var credentials = new Heimdall.Agent.Daemon.Infrastructure.AgentRequestCredentials(store, config);

            // No certificate yet: the shared key.
            var body = CrashBody("HW-SIG-AGENT");
            var keyed = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress!, CrashPath)) { Content = new ByteArrayContent(body) };
            keyed.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            var keyHeaders = credentials.HeadersFor(HttpMethod.Post, keyed.RequestUri!, body);
            Assert.False(Heimdall.Agent.Daemon.Infrastructure.AgentRequestCredentials.IsSigned(keyHeaders));
            foreach (var (name, value) in keyHeaders) keyed.Headers.Add(name, value);
            Assert.True(keyed.Headers.Contains(AgentCredentials.HttpHeaderName));

            using (var scope = host.Services.CreateScope())
            {
                var issued = await scope.ServiceProvider.GetRequiredService<PkiService>().IssueAsync(
                    new IssueCertificateRequest { Kind = "computer", MachineIdentifier = "HW-SIG-AGENT", CsrPem = store.EnsureRequest() }, "test");
                agentConfig.MqttClientCertificatePem = issued.CertificatePem.TrimEnd() + "\n" + issued.IssuerPem;
            }

            var signed = new HttpRequestMessage(HttpMethod.Post, new Uri(client.BaseAddress!, CrashPath)) { Content = new ByteArrayContent(body) };
            signed.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            var signedHeaders = credentials.HeadersFor(HttpMethod.Post, signed.RequestUri!, body);
            Assert.True(Heimdall.Agent.Daemon.Infrastructure.AgentRequestCredentials.IsSigned(signedHeaders));
            foreach (var (name, value) in signedHeaders) signed.Headers.Add(name, value);
            Assert.False(signed.Headers.Contains(AgentCredentials.HttpHeaderName));
            Assert.StartsWith("cert:", credentials.CurrentCredential(), StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(signed)).StatusCode);
            Assert.Equal(new[] { "HW-SIG-AGENT" }, await StoredCrashDevicesAsync(host.Services));
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    private static async Task<Guid> StationBoundToAsync(IServiceProvider services, string machineIdentifier)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var pc = await db.ClientPcs.IgnoreQueryFilters().SingleAsync(p => p.MachineIdentifier == machineIdentifier);
        var station = new Machine { Id = Guid.NewGuid(), Name = "Press", CustomIdentifier = "OP-" + machineIdentifier, OrganizationId = pc.OrganizationId };
        db.Machines.Add(station);
        db.StationControllers.Add(new StationController { MachineId = station.Id, ClientPcId = pc.Id });
        await db.SaveChangesAsync();
        return station.Id;
    }

    private static byte[] TicketBody(Guid station) =>
        JsonSerializer.SerializeToUtf8Bytes(new { machineId = station, alarmCode = "ALM-1", title = "Fault", description = "x", priority = "High" });

    [Fact]
    public async Task MachineRaisedTicket_SignedByTheBoundDevice_IsCreated_OtherwiseRefused()
    {
        await using var host = Host();
        var client = host.CreateClient();
        using var device = await DeviceAsync(host.Services, "HW-SIG-T");
        using var stranger = await DeviceAsync(host.Services, "HW-SIG-S");
        var station = await StationBoundToAsync(host.Services, "HW-SIG-T");
        const string path = "/api/v1/tickets/machine-raised";

        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(Signed(path, TicketBody(station), device))).StatusCode);
        // Another device's valid signature: its device is not bound to the station.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Signed(path, TicketBody(station), stranger))).StatusCode);
        // A header naming the bound device does not help a signed call of another device.
        var claimed = Signed(path, TicketBody(station), stranger);
        claimed.Headers.Add(AgentCredentials.MachineIdentifierHeaderName, "HW-SIG-T");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(claimed)).StatusCode);

        // Once pinned, the shared key no longer raises tickets in the device's name.
        await host.Services.GetRequiredService<IMqttDeviceAuthenticator>().PinAsync("HW-SIG-T", device.Thumbprint);
        var keyed = Keyed(path, TicketBody(station));
        keyed.Headers.Add(AgentCredentials.MachineIdentifierHeaderName, "HW-SIG-T");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(keyed)).StatusCode);
    }

    [Fact]
    public async Task MachineRaisedTicket_InCertificateOnly_RefusesTheAgentKey_ButNotTheBffServiceKey()
    {
        const string serviceKey = "bff-service-key-0123456789abcdef0123456789";
        await using var host = _factory.WithWebHostBuilder(b => b
            .UseSetting(AgentCredentials.KeyEnvironmentVariable, AgentKey)
            .UseSetting(BffServiceKey.EnvironmentVariable, serviceKey)
            .UseSetting(MqttDeviceAuthenticationSettings.ModeVariable, "CertificateOnly"));
        var client = host.CreateClient();
        await DeviceAsync(host.Services, "HW-SIG-K");
        var station = await StationBoundToAsync(host.Services, "HW-SIG-K");
        const string path = "/api/v1/tickets/machine-raised";

        var keyed = Keyed(path, TicketBody(station));
        keyed.Headers.Add(AgentCredentials.MachineIdentifierHeaderName, "HW-SIG-K");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(keyed)).StatusCode);
        var bff = Signed(path, TicketBody(station), signer: null);
        bff.Headers.Add(BffServiceKey.HeaderName, serviceKey);
        Assert.Equal(HttpStatusCode.Created, (await client.SendAsync(bff)).StatusCode);
    }
}
