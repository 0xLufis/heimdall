using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// <c>POST api/v1/CertificateManagement/mqtt-device</c> through the real pipeline (session authentication, the
/// <c>ItAdministration</c> policy, the tenant scope): an organisation's IT administrator issues device certificates for
/// its own client PCs only, other roles are refused.
/// </summary>
public sealed class MqttDeviceEnrolmentEndpointTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string OrgA = "org-enrol-a";
    private const string OrgB = "org-enrol-b";
    private readonly CustomWebApplicationFactory _factory;

    public MqttDeviceEnrolmentEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (db.AuthSessions.Any(s => s.Token == "enrol-tok-itadmin-a")) return;
        foreach (var org in new[] { OrgA, OrgB }) db.AuthOrganizations.Add(new AuthOrganization { Id = org, Name = org });
        Seed(db, "itadmin-a", HeimdallRoles.ItAdmin, OrgA);
        Seed(db, "tech-a", HeimdallRoles.Technician, OrgA);
        Seed(db, "itadmin-noorg", HeimdallRoles.ItAdmin, null);
        db.SaveChanges();
    }

    private static void Seed(AppDbContext db, string name, string role, string? organization)
    {
        db.AuthUsers.Add(new AuthUser { Id = $"usr-enrol-{name}", Name = name, Email = $"enrol-{name}@fake-factory.internal", Role = role });
        if (organization != null) db.AuthMembers.Add(new AuthMember { Id = $"mem-enrol-{name}", OrganizationId = organization, UserId = $"usr-enrol-{name}" });
        db.AuthSessions.Add(new AuthSession
        {
            Id = $"s-enrol-{name}",
            Token = $"enrol-tok-{name}",
            UserId = $"usr-enrol-{name}",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            ActiveOrganizationId = organization
        });
    }

    private HttpClient Client(string name)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"enrol-tok-{name}");
        return client;
    }

    private async Task<ClientPc> AddPcAsync(string machineIdentifier, string organization)
    {
        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        var pc = new ClientPc
        {
            Id = Guid.NewGuid(),
            Name = machineIdentifier,
            Hostname = "ipc-" + machineIdentifier.ToLowerInvariant(),
            MachineIdentifier = machineIdentifier,
            MacAddress = "00:00:00:00:" + RandomNumberGenerator.GetHexString(2) + ":02",
            OrganizationId = organization
        };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();
        return pc;
    }

    private static string Csr(string machineIdentifier)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + machineIdentifier, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSigningRequestPem();
    }

    [Fact]
    public void Endpoint_RequiresTheItAdministrationPolicy()
    {
        Assert.Equal(AuthorizationPolicies.ItAdministration, typeof(CertificateManagementController).GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        var action = typeof(CertificateManagementController).GetMethod(nameof(CertificateManagementController.IssueMqttDeviceCertificate))!;
        Assert.Null(action.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Null(action.GetCustomAttribute<AuthorizeAttribute>());
    }

    [Fact]
    public async Task OrganisationItAdmin_IssuesForItsOwnClientPc_NotForAnotherOrganisations_AndOtherRolesAreRefused()
    {
        var own = await AddPcAsync("HW-ENROL-A", OrgA);
        var foreign = await AddPcAsync("HW-ENROL-B", OrgB);
        var itAdmin = Client("itadmin-a");

        var issued = await itAdmin.PostAsJsonAsync("/api/v1/CertificateManagement/mqtt-device", new { clientPcId = own.Id, csrPem = Csr("anything") });
        Assert.Equal(HttpStatusCode.OK, issued.StatusCode);
        var body = JsonDocument.Parse(await issued.Content.ReadAsStringAsync()).RootElement;
        Assert.True(body.GetProperty("commandQueued").GetBoolean());
        using (var leaf = X509Certificate2.CreateFromPem(body.GetProperty("certificatePem").GetString()!))
        {
            // The names come from the client PC, not from the request.
            Assert.Equal("HW-ENROL-A", Heimdall.Contracts.Mqtt.MqttDeviceCertificate.TryReadMachineIdentifier(leaf, out _));
        }

        // Another organisation's client PC is invisible: 404, nothing issued or queued for it.
        var refused = await itAdmin.PostAsJsonAsync("/api/v1/CertificateManagement/mqtt-device", new { clientPcId = foreign.Id, csrPem = Csr("HW-ENROL-B") });
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);

        // A role without IT administration, and an IT administrator without an active organisation.
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("tech-a").PostAsJsonAsync("/api/v1/CertificateManagement/mqtt-device",
            new { clientPcId = own.Id, csrPem = Csr("HW-ENROL-A") })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Client("itadmin-noorg").PostAsJsonAsync("/api/v1/CertificateManagement/mqtt-device",
            new { clientPcId = foreign.Id, csrPem = Csr("HW-ENROL-B") })).StatusCode);

        var dbFactory = _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        var certificates = await db.ClientCertificates.IgnoreQueryFilters().Where(c => c.ClientPcId == own.Id || c.ClientPcId == foreign.Id).ToListAsync();
        var certificate = Assert.Single(certificates);
        Assert.Equal(own.Id, certificate.ClientPcId);
        Assert.Equal(OrgA, certificate.OrganizationId);
        Assert.False(await db.QueuedAgentCommands.IgnoreQueryFilters().AnyAsync(c => c.ClientPcId == foreign.Id));
        var audit = await db.AuditLogs.IgnoreQueryFilters().SingleAsync(a => a.Action == MqttDeviceCertificateIssuance.IssuedAuditAction && a.EntityId == own.Id.ToString());
        Assert.Equal(OrgA, audit.OrganizationId);
        Assert.Contains("enrol-itadmin-a@fake-factory.internal", audit.UserId, StringComparison.Ordinal);
    }
}
