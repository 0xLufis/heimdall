using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Skills catalogue / certifications and ticket error templates are organization-scoped tables.</summary>
public class SkillsAndTicketTemplateTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public SkillsAndTicketTemplateTests(CustomWebApplicationFactory factory) => _factory = factory;

    /// <summary>A request-scoped context as <see cref="TenantScopeMiddleware"/> would prepare it.</summary>
    private static (AppDbContext Db, ControllerContext Context) Scoped(TestDbContextFactory factory, string? scope)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = scope;
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-" + (scope ?? "platform"), HeimdallRoles.SystemAdmin) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return (db, new ControllerContext { HttpContext = http });
    }

    private static SkillsController Skills(TestDbContextFactory factory, string? scope)
    {
        var (db, context) = Scoped(factory, scope);
        return new SkillsController(db) { ControllerContext = context };
    }

    [Fact]
    public async Task Skills_AreScopedPerOrganization_SharedOnesReadOnlyForTenants()
    {
        var factory = TestSupport.NewFactory("skills");
        var shared = (SkillDefinitionDto)((CreatedAtActionResult)(await Skills(factory, null).CreateSkillDefinition(
            new SkillDefinitionDto { Code = "hv-safety", Name = "HV safety", Category = SkillCategory.SafetyClearance })).Result!).Value!;
        Assert.Null(shared.OrganizationId);
        Assert.Equal("HV-SAFETY", shared.Code);

        var chosenId = Guid.NewGuid();
        var own = (SkillDefinitionDto)((CreatedAtActionResult)(await Skills(factory, "org-a").CreateSkillDefinition(
            new SkillDefinitionDto { Id = chosenId, Code = "TC3", Name = "TwinCAT 3", OrganizationId = "org-b" })).Result!).Value!;
        Assert.NotEqual(chosenId, own.Id);                                // the server assigns the id (review r9 C-8)
        Assert.Equal("org-a", own.OrganizationId);                       // a tenant cannot pick another organization
        Assert.IsType<CreatedAtActionResult>((await Skills(factory, "org-b").CreateSkillDefinition(new SkillDefinitionDto { Code = "TC3", Name = "TwinCAT 3 (B)" })).Result);
        Assert.IsType<ConflictObjectResult>((await Skills(factory, "org-a").CreateSkillDefinition(new SkillDefinitionDto { Code = "tc3", Name = "dup" })).Result);

        var catalogA = (List<SkillDefinitionDto>)((OkObjectResult)(await Skills(factory, "org-a").GetSkillCatalog()).Result!).Value!;
        Assert.Equal(new[] { "HV-SAFETY", "TC3" }, catalogA.Select(s => s.Code).OrderBy(c => c));
        Assert.Single(catalogA, s => s.Code == "TC3" && s.OrganizationId == "org-a");

        Assert.Equal(403, ((ObjectResult)(await Skills(factory, "org-a").UpdateSkillDefinition(shared.Id, new SkillDefinitionDto { Name = "x" })).Result!).StatusCode);
        Assert.Equal(403, ((ObjectResult)await Skills(factory, "org-a").DeleteSkillDefinition(shared.Id)).StatusCode);
        Assert.IsType<OkObjectResult>((await Skills(factory, "org-a").UpdateSkillDefinition(own.Id, new SkillDefinitionDto { Name = "TwinCAT 3 Motion", Category = SkillCategory.TechnologyKnowHow })).Result);

        // Certifications carry the organization; the list endpoint returns them with the user's name.
        await using (var db = factory.CreateDbContext())
        {
            db.AuthUsers.AddRange(new AuthUser { Id = "usr-ada", Name = "Ada", Email = "ada@example.com" }, new AuthUser { Id = "usr-bob", Name = "Bob", Email = "bob@b.example" });
            db.AuthMembers.AddRange(new AuthMember { Id = "m-ada", OrganizationId = "org-a", UserId = "usr-ada" }, new AuthMember { Id = "m-bob", OrganizationId = "org-b", UserId = "usr-bob" });
            await db.SaveChangesAsync();
        }
        // Review r9 C-8: only users of the organisation, and the verifier is the caller, not the body.
        Assert.IsType<BadRequestObjectResult>((await Skills(factory, "org-a").AssignSkillToUser(new AssignSkillRequest("usr-bob", shared.Id))).Result);
        Assert.IsType<BadRequestObjectResult>((await Skills(factory, "org-a").AssignSkillToUser(new AssignSkillRequest("usr-nobody", shared.Id))).Result);
        var cert = (PersonnelSkillDto)((OkObjectResult)(await Skills(factory, "org-a").AssignSkillToUser(new AssignSkillRequest("usr-ada", shared.Id) { VerifiedBy = "plant_director" })).Result!).Value!;
        Assert.Equal("org-a", cert.OrganizationId);
        Assert.Equal("u-org-a", cert.VerifiedBy);
        var listed = (List<PersonnelSkillDto>)((OkObjectResult)(await Skills(factory, "org-a").ListPersonnelSkills(null)).Result!).Value!;
        Assert.Equal("Ada", Assert.Single(listed).UserName);
        Assert.Empty((List<PersonnelSkillDto>)((OkObjectResult)(await Skills(factory, "org-b").ListPersonnelSkills(null)).Result!).Value!);

        // Deleting a catalogue entry removes its certifications.
        Assert.IsType<NoContentResult>(await Skills(factory, null).DeleteSkillDefinition(shared.Id));
        await using var check = factory.CreateDbContext();
        Assert.False(await check.PersonnelSkills.AnyAsync());
    }

    [Fact]
    public async Task SkillCategories_SerialiseByName()
    {
        var created = await _factory.CreateClient().PostAsJsonAsync("/api/v1/skills/catalog",
            new { code = "SER-" + Guid.NewGuid().ToString("N")[..6], name = "Serialised", category = "MachineAuthorization" });
        var body = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("MachineAuthorization", body.GetProperty("category").GetString());
    }

    private static TicketTemplateController Templates(TestDbContextFactory factory, string? scope)
    {
        var (db, context) = Scoped(factory, scope);
        return new TicketTemplateController(db) { ControllerContext = context };
    }

    private static TicketErrorTemplateDto Template(string code, string category = "Error") => new()
    {
        ErrorCode = code,
        Category = category,
        ShortDescription = $"{code} short",
        ErrorGroup = "Motion & Drive",
        DefaultTags = new() { "#Motion", "#Motion", " " },
        AffectedMachineTypes = new() { "Milling" },
        SampleFbState = new SampleFbStateDto { BlockName = "FB_Axis", State = "ERROR_STOP" }
    };

    [Fact]
    public async Task TicketTemplates_CrudFilterImport_AndScope()
    {
        var factory = TestSupport.NewFactory("templates");
        var created = (TicketErrorTemplateDto)((CreatedAtActionResult)(await Templates(factory, "org-a").Create(Template("e-mot-01"), default)).Result!).Value!;
        Assert.Equal("E-MOT-01", created.ErrorCode);
        Assert.Equal(new[] { "#Motion" }, created.DefaultTags);
        Assert.Equal("FB_Axis", created.SampleFbState!.BlockName);
        Assert.Equal("org-a", created.OrganizationId);

        Assert.IsType<BadRequestObjectResult>((await Templates(factory, "org-a").Create(Template("X", category: "Nonsense"), default)).Result);
        Assert.IsType<ConflictObjectResult>((await Templates(factory, "org-a").Create(Template("E-MOT-01"), default)).Result);

        var import = (TicketErrorTemplateImportResultDto)((OkObjectResult)(await Templates(factory, null).Import(
            new List<TicketErrorTemplateDto> { Template("P-CAL-01", "Prevention"), Template("E-MOT-01"), Template("", "Error") }, null, default)).Result!).Value!;
        Assert.Equal((2, 0, 1), (import.Created, import.Updated, import.Rejected.Count));   // shared scope: E-MOT-01 is new there

        var listA = (TicketErrorTemplateListDto)((OkObjectResult)(await Templates(factory, "org-a").List(null, null, null, null, default)).Result!).Value!;
        Assert.Equal(3, listA.Total);
        Assert.Equal(new[] { "Error", "Prevention" }, listA.Categories.OrderBy(c => c));
        var prevention = (TicketErrorTemplateListDto)((OkObjectResult)(await Templates(factory, "org-a").List("prevention", null, null, null, default)).Result!).Value!;
        Assert.Equal("P-CAL-01", Assert.Single(prevention.Templates).ErrorCode);
        var milling = (TicketErrorTemplateListDto)((OkObjectResult)(await Templates(factory, "org-b").List(null, "mill", "e-mot", null, default)).Result!).Value!;
        Assert.Equal(new string?[] { null }, milling.Templates.Select(t => t.OrganizationId));   // org-b sees the shared one only

        var sharedId = milling.Templates.Single().Id;
        Assert.Equal(403, ((ObjectResult)(await Templates(factory, "org-b").Update(sharedId, Template("E-MOT-01"), default)).Result!).StatusCode);
        Assert.Equal(403, ((ObjectResult)await Templates(factory, "org-b").Delete(sharedId, default)).StatusCode);
        Assert.IsType<NotFoundResult>(await Templates(factory, "org-b").Delete(created.Id, default));
        Assert.IsType<NoContentResult>(await Templates(factory, "org-a").Delete(created.Id, default));
    }

    /// <summary>The sample FB error word goes into the TwinCAT export's PLC source: integer literals only (review r10 D-5).</summary>
    [Theory]
    [InlineData("16#4330", true)]
    [InlineData("4012", true)]
    [InlineData("-7", true)]
    [InlineData("2#1010_0001", true)]
    [InlineData(null, true)]
    [InlineData("1001,\n    E_SAFETY_OK := 0", false)]
    [InlineData("1) DINT;", false)]
    [InlineData("16#", false)]
    [InlineData("16#G1", false)]
    [InlineData("1__0", false)]
    public void TicketTemplate_SampleErrorWord_MustBeAnIecIntegerLiteral(string? errorCode, bool valid)
    {
        var dto = new TicketErrorTemplateDto
        {
            ErrorCode = "E-1",
            ShortDescription = "x",
            Category = TicketErrorTemplateCategories.Error,
            SampleFbState = new SampleFbStateDto { BlockName = "FB", State = "ERROR", ErrorCode = errorCode },
        };
        Assert.Equal(valid, dto.Validate() is null);
    }
}
