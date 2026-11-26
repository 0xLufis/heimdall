using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

public class MfaAndActiveDirectoryTests
{
    private class TestDbContextFactory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public TestDbContextFactory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(_options));
    }

    [Fact]
    public async Task MfaEvaluation_SysAdminAlwaysRequiresMfa()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new MfaPolicyController(factory, NullLogger<MfaPolicyController>.Instance);

        var request = new MfaEvaluationRequestDto
        {
            Role = "SystemAdministrator",
            LastMfaAt = DateTimeOffset.UtcNow.AddMinutes(-5) // 5 minutes ago
        };

        var result = await controller.EvaluateMfa(request) as OkObjectResult;
        Assert.NotNull(result);
        var eval = result.Value as MfaEvaluationResultDto;
        Assert.NotNull(eval);
        Assert.True(eval.MfaRequired);
        Assert.True(eval.IsExpired);
        Assert.Equal("always", eval.AppliedThreshold);
    }

    [Fact]
    public async Task MfaEvaluation_EngineerWeeklyThreshold_ValidWithin7Days_ExpiredAfter7Days()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new MfaPolicyController(factory, NullLogger<MfaPolicyController>.Instance);

        // Within 7 days (e.g. 3 days ago) -> valid, not required
        var validReq = new MfaEvaluationRequestDto
        {
            Role = "Engineer",
            LastMfaAt = DateTimeOffset.UtcNow.AddDays(-3)
        };
        var validRes = (await controller.EvaluateMfa(validReq) as OkObjectResult)?.Value as MfaEvaluationResultDto;
        Assert.NotNull(validRes);
        Assert.False(validRes.MfaRequired);
        Assert.False(validRes.IsExpired);
        Assert.Equal("7d", validRes.AppliedThreshold);

        // After 7 days (e.g. 8 days ago) -> expired, MFA required
        var expiredReq = new MfaEvaluationRequestDto
        {
            Role = "Engineer",
            LastMfaAt = DateTimeOffset.UtcNow.AddDays(-8)
        };
        var expiredRes = (await controller.EvaluateMfa(expiredReq) as OkObjectResult)?.Value as MfaEvaluationResultDto;
        Assert.NotNull(expiredRes);
        Assert.True(expiredRes.MfaRequired);
        Assert.True(expiredRes.IsExpired);
    }

    [Fact]
    public async Task MfaEvaluation_TechnicianMonthlyThreshold_ValidWithin30Days_ExpiredAfter30Days()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new MfaPolicyController(factory, NullLogger<MfaPolicyController>.Instance);

        // Within 30 days (e.g. 15 days ago) -> valid
        var validReq = new MfaEvaluationRequestDto
        {
            Role = "Technician",
            LastMfaAt = DateTimeOffset.UtcNow.AddDays(-15)
        };
        var validRes = (await controller.EvaluateMfa(validReq) as OkObjectResult)?.Value as MfaEvaluationResultDto;
        Assert.NotNull(validRes);
        Assert.False(validRes.MfaRequired);
        Assert.Equal("30d", validRes.AppliedThreshold);

        // After 30 days (e.g. 35 days ago) -> expired
        var expiredReq = new MfaEvaluationRequestDto
        {
            Role = "Technician",
            LastMfaAt = DateTimeOffset.UtcNow.AddDays(-35)
        };
        var expiredRes = (await controller.EvaluateMfa(expiredReq) as OkObjectResult)?.Value as MfaEvaluationResultDto;
        Assert.NotNull(expiredRes);
        Assert.True(expiredRes.MfaRequired);
        Assert.True(expiredRes.IsExpired);
    }

    /// <summary>
    /// <c>GET /api/v1/systemsettings/mfa-policy/me</c>: any signed-in user learns what the stored policy means for
    /// them; the role is the session's, not a request value (the web app's former BFF copy of the policy is gone).
    /// </summary>
    [Fact]
    public async Task MfaEvaluation_ForCaller_UsesTheSessionRoleAndTheStoredPolicy()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new MfaPolicyController(factory, NullLogger<MfaPolicyController>.Instance)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "Technician")], "test"))
                }
            }
        };

        var recent = (await controller.EvaluateForCaller(DateTimeOffset.UtcNow.AddDays(-3), CancellationToken.None)).Result as OkObjectResult;
        var recentEval = Assert.IsType<MfaEvaluationResultDto>(recent?.Value);
        Assert.False(recentEval.MfaRequired);
        Assert.Equal("30d", recentEval.AppliedThreshold);

        // A stored policy wins over the default: technicians now re-verify every sign-in.
        var policy = new MfaPolicyDto
        {
            Enabled = true,
            DefaultThreshold = "7d",
            Rules = [new MfaGroupRuleDto { TargetType = "role", TargetName = "Technician", ForceMfa = true, TimeoutThreshold = "always" }]
        };
        await controller.UpdateMfaPolicy(policy);
        var stored = (await controller.EvaluateForCaller(DateTimeOffset.UtcNow.AddDays(-3), CancellationToken.None)).Result as OkObjectResult;
        var storedEval = Assert.IsType<MfaEvaluationResultDto>(stored?.Value);
        Assert.True(storedEval.MfaRequired);
        Assert.Equal("always", storedEval.AppliedThreshold);
    }

    /// <summary>
    /// <c>mfa-policy/me</c> matches the session's role ids (<c>system_admin</c>) against the rules' role names
    /// (<c>SystemAdministrator</c>): every Heimdall role against the default policy (review r8 L4: a system
    /// administrator used to fall through to the 7-day default although the policy says "always").
    /// </summary>
    [Theory]
    [InlineData(HeimdallRoles.SystemAdmin, "always", "SystemAdministrator")]
    [InlineData(HeimdallRoles.Engineer, "7d", "Engineer")]
    [InlineData(HeimdallRoles.Technician, "30d", "Technician")]
    [InlineData(HeimdallRoles.HeimdallAdmin, "7d", null)]
    [InlineData(HeimdallRoles.Admin, "7d", null)]
    [InlineData(HeimdallRoles.PlantDirector, "7d", null)]
    [InlineData(HeimdallRoles.ItAdmin, "7d", null)]
    [InlineData(HeimdallRoles.ItSiteAdmin, "7d", null)]
    [InlineData(HeimdallRoles.EngineeringAdmin, "7d", null)]
    [InlineData(HeimdallRoles.PlantEngineeringManager, "7d", null)]
    [InlineData(HeimdallRoles.SeniorEngineeringManager, "7d", null)]
    [InlineData(HeimdallRoles.GroupLeader, "7d", null)]
    [InlineData(HeimdallRoles.ShiftLeader, "7d", null)]
    [InlineData(HeimdallRoles.LeadEngineer, "7d", null)]
    [InlineData(HeimdallRoles.ControlsEngineer, "7d", null)]
    [InlineData(HeimdallRoles.OperativePlanner, "7d", null)]
    [InlineData(HeimdallRoles.Operator, "7d", null)]
    [InlineData(HeimdallRoles.Manager, "7d", null)]
    [InlineData(HeimdallRoles.User, "7d", null)]
    public void MfaEvaluation_ForSession_MatchesTheRoleIdAgainstTheRuleName(string role, string threshold, string? rule)
    {
        var result = MfaPolicyController.EvaluateForSession(MfaPolicyController.GetDefaultMfaPolicy(), new[] { role }, DateTimeOffset.UtcNow.AddMinutes(-5));
        Assert.Equal(threshold, result.AppliedThreshold);
        Assert.Equal(rule, result.MatchedRuleTarget);
        Assert.Equal(threshold == "always", result.MfaRequired);
    }

    [Fact]
    public void MfaEvaluation_ForSession_FailsClosed_AndTakesTheStrictestMatch()
    {
        var policy = MfaPolicyController.GetDefaultMfaPolicy();
        var recent = DateTimeOffset.UtcNow.AddMinutes(-5);

        // No role, or a role Heimdall does not know: the strictest role rule.
        Assert.Equal("always", MfaPolicyController.EvaluateForSession(policy, Array.Empty<string>(), recent).AppliedThreshold);
        Assert.Equal("always", MfaPolicyController.EvaluateForSession(policy, new[] { "intruder" }, recent).AppliedThreshold);
        Assert.Equal("always", MfaPolicyController.EvaluateForSession(policy, new[] { HeimdallRoles.Technician, "intruder" }, recent).AppliedThreshold);
        // Several roles (the dev administrator has six): the strictest rule among them.
        Assert.Equal("always", MfaPolicyController.EvaluateForSession(policy, new[] { HeimdallRoles.Technician, HeimdallRoles.SystemAdmin }, recent).AppliedThreshold);
        Assert.Equal("7d", MfaPolicyController.EvaluateForSession(policy, new[] { HeimdallRoles.Technician, HeimdallRoles.Engineer }, recent).AppliedThreshold);

        // A rule may name the role by id or by display name.
        var byId = new MfaPolicyDto
        {
            DefaultThreshold = "30d",
            Rules = [new MfaGroupRuleDto { TargetType = "role", TargetName = "lead_engineer", TimeoutThreshold = "12h" }]
        };
        Assert.Equal("12h", MfaPolicyController.EvaluateForSession(byId, new[] { HeimdallRoles.LeadEngineer }, recent).AppliedThreshold);
        Assert.Equal("12h", MfaPolicyController.EvaluateMfaInternal(byId, new MfaEvaluationRequestDto { Role = "LeadEngineer", LastMfaAt = recent }).AppliedThreshold);
        Assert.Equal("30d", MfaPolicyController.EvaluateForSession(byId, new[] { HeimdallRoles.Engineer }, recent).AppliedThreshold);

        // Sandbox: a stricter group rule is no longer hidden by a matching role rule.
        var sandbox = MfaPolicyController.EvaluateMfaInternal(policy, new MfaEvaluationRequestDto { Role = "Technician", Groups = ["Maintenance Leads"], LastMfaAt = recent });
        Assert.Equal("14d", sandbox.AppliedThreshold);
    }

    /// <summary>Reading, writing and testing the policy stay SystemAdministration (review ssr-bff 4.9); only the caller's own outcome is open to every signed-in user.</summary>
    [Theory]
    [InlineData(nameof(MfaPolicyController.GetMfaPolicy), AuthorizationPolicies.SystemAdministration)]
    [InlineData(nameof(MfaPolicyController.UpdateMfaPolicy), AuthorizationPolicies.SystemAdministration)]
    [InlineData(nameof(MfaPolicyController.EvaluateMfa), AuthorizationPolicies.SystemAdministration)]
    [InlineData(nameof(MfaPolicyController.EvaluateForCaller), null)]
    public void MfaPolicyEndpoints_RequireTheirPolicy(string action, string? policy)
    {
        var authorize = typeof(MfaPolicyController).GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>().Single();
        Assert.Equal(policy, authorize.Policy);
        Assert.Empty(typeof(MfaPolicyController).GetMethod(action)!.GetCustomAttributes<AllowAnonymousAttribute>());
    }

    [Fact]
    public async Task MfaEvaluation_AnyCustomSecurityGroupRule_CanBeConfiguredAndEvaluated()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new MfaPolicyController(factory, NullLogger<MfaPolicyController>.Instance);

        // Custom policy with QA group rule set to 24h
        var customPolicy = new MfaPolicyDto
        {
            Enabled = true,
            DefaultThreshold = "7d",
            Rules = new List<MfaGroupRuleDto>
            {
                new()
                {
                    Id = "rule-qa",
                    TargetType = "group",
                    TargetName = "Quality Assurance",
                    ForceMfa = true,
                    TimeoutThreshold = "24h"
                }
            }
        };

        await controller.UpdateMfaPolicy(customPolicy);

        var evalReq = new MfaEvaluationRequestDto
        {
            Role = "Viewer",
            Groups = new List<string> { "Quality Assurance" },
            LastMfaAt = DateTimeOffset.UtcNow.AddHours(-30) // 30h ago > 24h
        };

        var evalRes = (await controller.EvaluateMfa(evalReq) as OkObjectResult)?.Value as MfaEvaluationResultDto;
        Assert.NotNull(evalRes);
        Assert.True(evalRes.MfaRequired);
        Assert.True(evalRes.IsExpired);
        Assert.Equal("24h", evalRes.AppliedThreshold);
        Assert.Equal("Quality Assurance", evalRes.MatchedRuleTarget);
    }

#if HEIMDALL_DEV
    // Simulated discovery and import preview exist in dev builds only (HEIMDALL_DEV).
    [Fact]
    public async Task ActiveDirectory_DiscoveryAndTemplatingPreview_ExtractsVlanAndTags()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new ActiveDirectoryController(factory, NullLogger<ActiveDirectoryController>.Instance) { PlantDatasetPaths = TestSupport.SimulatedDirectoryDataset };

        var ousRes = await controller.GetOrganizationalUnits() as OkObjectResult;
        Assert.NotNull(ousRes);
        var ous = ousRes.Value as List<AdOrganizationalUnit>;
        Assert.NotNull(ous);
        Assert.True(ous.Count >= 4);

        // Test preview with custom tag templates
        var previewReq = new AdImportPreviewRequest
        {
            SelectedOuPaths = new List<string> { "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp" },
            TagTemplates = new Dictionary<string, string>
            {
                { "location", "{LOCATION}" },
                { "purpose", "{PURPOSE}" },
                { "vlan_id", "{VLAN_ID}" }
            }
        };

        var previewRes = controller.PreviewImport(previewReq) as OkObjectResult;
        Assert.NotNull(previewRes);

        // IT Admin approves OU for read_write access before ingestion
        await controller.ApproveOrganizationalUnit(new AdOuApprovalRequest
        {
            OuPath = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp",
            AccessLevel = "read_write",
            Notes = "Approved for plant production"
        });

        // Import hosts
        var importReq = new AdHostImportRequest
        {
            Hosts = new List<AdHostPreviewItem>
            {
                new()
                {
                    Hostname = "CPC-L06-ROB-01",
                    Name = "Kuka Robot Controller 01",
                    IpAddress = "10.10.10.11",
                    MacAddress = "00:1A:2B:3C:4D:11",
                    VlanId = 10,
                    VlanName = "VLAN 10 - Production Line",
                    Subnet = "10.10.10.0/24",
                    AdOuPath = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp",
                    OuTags = new Dictionary<string, string> { { "location", "Line 06 - Hall A" } }
                }
            }
        };

        var importRes = await controller.ImportHosts(importReq) as OkObjectResult;
        Assert.NotNull(importRes);

        // Verify persisted in DB
        using var verifyDb = factory.CreateDbContext();
        var savedPc = await verifyDb.ClientPcs.FirstOrDefaultAsync(p => p.Hostname == "CPC-L06-ROB-01");
        Assert.NotNull(savedPc);
        Assert.Equal(10, savedPc.VlanId);
        Assert.Equal("10.10.10.0/24", savedPc.Subnet);
        Assert.Equal("OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp", savedPc.AdOuPath);
    }

#endif

    [Fact]
    public async Task ActiveDirectory_ImportHosts_EnforcesItAdminReadWriteOuApproval()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new ActiveDirectoryController(factory, NullLogger<ActiveDirectoryController>.Instance);

        var importReq = new AdHostImportRequest
        {
            Hosts = new List<AdHostPreviewItem>
            {
                new()
                {
                    Hostname = "CPC-L06-AOI-01",
                    Name = "Cognex VisionPro IPC 01",
                    IpAddress = "10.10.20.31",
                    MacAddress = "00:1A:2B:3C:4D:31",
                    VlanId = 20,
                    VlanName = "VLAN 20 - Optical Quality Inspection",
                    Subnet = "10.10.20.0/24",
                    AdOuPath = "OU=AOI-Vision,OU=VLAN20-Inspection,DC=factory,DC=corp"
                }
            }
        };

        // 1. Unapproved OU must be rejected with 403 Forbidden
        var unapprovedRes = await controller.ImportHosts(importReq) as ObjectResult;
        Assert.NotNull(unapprovedRes);
        Assert.Equal(403, unapprovedRes.StatusCode);

        // 2. Read-Only approved OU must also be rejected with 403 Forbidden
        await controller.ApproveOrganizationalUnit(new AdOuApprovalRequest
        {
            OuPath = "OU=AOI-Vision,OU=VLAN20-Inspection,DC=factory,DC=corp",
            AccessLevel = "read_only",
            Notes = "Inspection discovery only"
        });
        var readOnlyRes = await controller.ImportHosts(importReq) as ObjectResult;
        Assert.NotNull(readOnlyRes);
        Assert.Equal(403, readOnlyRes.StatusCode);

        // 3. Read-Write approved OU must succeed with 200 OK
        await controller.ApproveOrganizationalUnit(new AdOuApprovalRequest
        {
            OuPath = "OU=AOI-Vision,OU=VLAN20-Inspection,DC=factory,DC=corp",
            AccessLevel = "read_write",
            Notes = "Full read/write approved by IT Admin"
        });
        var successRes = await controller.ImportHosts(importReq) as OkObjectResult;
        Assert.NotNull(successRes);

#if HEIMDALL_DEV
        // The simulated OU listing exists in dev builds only.
        // Verify OU listing reflects governance status
        var directory = new ActiveDirectoryController(factory, NullLogger<ActiveDirectoryController>.Instance) { PlantDatasetPaths = TestSupport.SimulatedDirectoryDataset };
        var listRes = await directory.GetOrganizationalUnits() as OkObjectResult;
        Assert.NotNull(listRes);
        var ous = listRes.Value as List<AdOrganizationalUnit>;
        Assert.NotNull(ous);
        var aoiOu = ous.FirstOrDefault(o => o.OuPath.Contains("AOI-Vision"));
        Assert.NotNull(aoiOu);
        Assert.True(aoiOu.IsApproved);
        Assert.Equal("read_write", aoiOu.AccessLevel);
#endif
    }

#if HEIMDALL_DEV
    [Fact]
    public async Task ActiveDirectory_SimulatedDirectory_WithoutADataset_InventsNoOus()
    {
        var factory = TestSupport.NewFactory("ad-no-dataset");
        var missing = Path.Combine(Path.GetTempPath(), $"heimdall-no-dataset-{Guid.NewGuid():N}", "enterprise_plant_dataset.json");
        var controller = new ActiveDirectoryController(factory, NullLogger<ActiveDirectoryController>.Instance) { PlantDatasetPaths = new[] { missing } };

        var ous = Assert.IsType<List<AdOrganizationalUnit>>(Assert.IsType<OkObjectResult>(await controller.GetOrganizationalUnits()).Value);
        Assert.Empty(ous);
        var preview = Assert.IsType<AdImportPreviewResponse>(Assert.IsType<OkObjectResult>(controller.PreviewImport(new AdImportPreviewRequest())).Value);
        Assert.Equal(0, preview.TotalFound);
        Assert.Empty(preview.Preview);
        var connection = JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(controller.TestConnection()).Value);
        Assert.Contains("\"Status\":\"NoDataset\"", connection);
        Assert.Contains("no dataset", connection);

        // The plant dataset fixture is what the dev backend reads: its OUs, not built-in ones.
        var fixturePath = TestRepository.PathOf("fixtures", "enterprise_plant_dataset.json");
        var fromFixture = new ActiveDirectoryController(factory, NullLogger<ActiveDirectoryController>.Instance)
        {
            PlantDatasetPaths = new[] { missing, fixturePath }
        };
        var fixtureOus = Assert.IsType<List<AdOrganizationalUnit>>(Assert.IsType<OkObjectResult>(await fromFixture.GetOrganizationalUnits()).Value);
        using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
        var expected = fixture.RootElement.GetProperty("activeDirectoryOUs").EnumerateArray().Select(o => o.GetProperty("ouPath").GetString()).ToList();
        Assert.NotEmpty(expected);
        Assert.Equal(expected, fixtureOus.Select(o => o.OuPath));
        Assert.Contains("\"Status\":\"Connected\"", JsonSerializer.Serialize(Assert.IsType<OkObjectResult>(fromFixture.TestConnection()).Value));
    }

    [Fact]
    public void ActiveDirectory_TemplatingPreview_ResolvesDynamicKeyAndValueTokens()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new ActiveDirectoryController(factory, NullLogger<ActiveDirectoryController>.Instance) { PlantDatasetPaths = TestSupport.SimulatedDirectoryDataset };

        var previewReq = new AdImportPreviewRequest
        {
            SelectedOuPaths = new List<string> { "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp" },
            TagRules = new List<TagTemplateRule>
            {
                new() { KeyTemplate = "zone.{LOCATION}", ValueTemplate = "{MACHINE_TYPE}" },
                new() { KeyTemplate = "net.vlan_{VLAN_ID}", ValueTemplate = "{SUBNET}" },
                new() { KeyTemplate = "workstation.role", ValueTemplate = "{PURPOSE}" },
                new() { KeyTemplate = "fqdn", ValueTemplate = "{HOSTNAME}.factory.corp" },
            }
        };

        var previewRes = controller.PreviewImport(previewReq) as OkObjectResult;
        Assert.NotNull(previewRes);

        var val = previewRes.Value as AdImportPreviewResponse;
        Assert.NotNull(val);
        var previewList = val.Preview;
        Assert.NotEmpty(previewList);

        var firstHost = previewList.First();
        Assert.True(firstHost.OuTags.ContainsKey("zone.Line 06 - Hall A"));
        Assert.Equal("Manipulator", firstHost.OuTags["zone.Line 06 - Hall A"]);
        Assert.True(firstHost.OuTags.ContainsKey("net.vlan_10"));
        Assert.Equal("10.10.10.0/24", firstHost.OuTags["net.vlan_10"]);
        Assert.True(firstHost.OuTags.ContainsKey("workstation.role"));
        Assert.Equal("Robotic Pick & Place / Handling", firstHost.OuTags["workstation.role"]);
        Assert.True(firstHost.OuTags.ContainsKey("fqdn"));
        Assert.Equal($"{firstHost.Hostname}.factory.corp", firstHost.OuTags["fqdn"]);
    }

#endif

    [Fact]
    public async Task CertificateManagement_RootCaImportAndOuRuleAutoEnrollment()
    {
        var dbName = Guid.NewGuid().ToString();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new TestDbContextFactory(options);
        var controller = new CertificateManagementController(factory, NullLogger<CertificateManagementController>.Instance);

        // 1. Generate an X.509 cert to import as Root CA
        using var rsa = RSA.Create(2048);
        var certReq = new CertificateRequest("CN=Factory Corporate Root CA, O=Industrial Corp, C=US", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        certReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var testCert = certReq.CreateSelfSigned(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddYears(5));
        var pem = testCert.ExportCertificatePem();

        var importResult = await controller.ImportRootCertificate(new ImportRootCertRequest
        {
            RawPem = pem,
            ProfileName = "Corporate-Master-Root-CA"
        }) as OkObjectResult;

        Assert.NotNull(importResult);
        var rootRecord = importResult.Value as ClientCertificateRecord;
        Assert.NotNull(rootRecord);
        Assert.True(rootRecord.IsRootCa);
        Assert.Equal(testCert.Thumbprint, rootRecord.Thumbprint);

        // 2. The imported enterprise root is trusted; Heimdall's issuing CA (root-ca) is its own
        //    self-signed root, created on first use (a subordinate CA goes through root-ca/subordinate/*).
        var store = (await controller.GetTrustStore() as OkObjectResult)?.Value as List<TrustedCaCertificate>;
        Assert.NotNull(store);
        Assert.Contains(store, c => c.Thumbprint == testCert.Thumbprint && c.Source == "imported" && c.Status == "Active");

        var getRootRes = await controller.GetRootCa() as OkObjectResult;
        Assert.NotNull(getRootRes);
        var activeRoot = getRootRes.Value as ClientCertificateRecord;
        Assert.NotNull(activeRoot);
        Assert.True(activeRoot.IsRootCa);
        Assert.Equal("heimdall-self-signed", activeRoot.ProfileName);
        Assert.NotEqual(testCert.Thumbprint, activeRoot.Thumbprint);

        // 3. An auto-enrollment rule for the robot OU (nothing is seeded) and a client PC in that OU
        using (var db = factory.CreateDbContext())
        {
            db.OuCertificateRules.Add(new OuCertificateRule
            {
                Id = Guid.NewGuid(),
                OuPath = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp",
                ProfileName = "High-Assurance-Robotics-mTLS",
                ValidityYears = 2,
                AutoEnroll = true,
                KeyAlgorithm = "RSA-2048"
            });
            db.ClientPcs.Add(new ClientPc
            {
                Id = Guid.NewGuid(),
                Name = "Robot Controller IPC",
                Hostname = "CPC-L06-ROB-01",
                MacAddress = "00:AA:BB:CC:DD:01",
                AdOuPath = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp"
            });
            await db.SaveChangesAsync();
        }

        var syncRes = await controller.SyncOuCertificates() as OkObjectResult;
        Assert.NotNull(syncRes);

        using (var verifyDb = factory.CreateDbContext())
        {
            var pc = await verifyDb.ClientPcs.FirstOrDefaultAsync(p => p.Hostname == "CPC-L06-ROB-01");
            Assert.NotNull(pc);
            Assert.False(string.IsNullOrEmpty(pc.CertificateThumbprint));
            Assert.Equal("High-Assurance-Robotics-mTLS", pc.CertificateProfileName);
        }
    }

    [Fact]
    public void ActiveDirectory_Controllers_ConfiguredWithItAdministrationPolicy()
    {
        var adAttr = typeof(ActiveDirectoryController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();
        Assert.NotNull(adAttr);
        Assert.Equal("ItAdministration", adAttr.Policy);

        var sgAttr = typeof(SecurityGroupMappingController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();
        Assert.NotNull(sgAttr);
        Assert.Equal("ItAdministration", sgAttr.Policy);

        var certAttr = typeof(CertificateManagementController).GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>()
            .FirstOrDefault();
        Assert.NotNull(certAttr);
        Assert.Equal("ItAdministration", certAttr.Policy);
    }
}

