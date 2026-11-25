using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Parts-inventory catalogues in the backend: suppliers, asset templates, spare-part policies and the seed import.</summary>
public class PartsCatalogueTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static PartsCatalogueController Controller(TestDbContextFactory factory, string? scope)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = scope;
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-eng", HeimdallRoles.Engineer) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return new PartsCatalogueController(db) { ControllerContext = new ControllerContext { HttpContext = http } };
    }

    private static T Value<T>(ActionResult<T> result) => result.Value ?? (T)((ObjectResult)result.Result!).Value!;

    private static int Status<T>(ActionResult<T> result) => result.Result is ObjectResult o ? o.StatusCode ?? 200 : 200;

    private static string SourceFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>The repository's canonical dataset (the BFF's former seed) as an import body, plus the BFF's seed suppliers.</summary>
    private static PartsCatalogueImportDto CanonicalSeed()
    {
        // From this source file (the build output may live outside the repository, e.g. with --artifacts-path).
        var dir = new DirectoryInfo(Path.GetDirectoryName(SourceFile())!);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "fixtures", "canonical_inventory_dataset.json"))) dir = dir.Parent;
        Assert.NotNull(dir);
        var body = JsonSerializer.Deserialize<PartsCatalogueImportDto>(
            File.ReadAllText(Path.Combine(dir!.FullName, "fixtures", "canonical_inventory_dataset.json")), Web)!;
        body.Suppliers = new List<InventorySupplierDto>
        {
            new() { Id = "supp-siemens", Name = "Siemens Industry AG", LeadTimeDays = 5 },
            new() { Id = "supp-beckhoff", Name = "Beckhoff Automation GmbH & Co. KG", LeadTimeDays = 7 }
        };
        return body;
    }

    [Fact]
    public async Task Import_OfTheCanonicalSeed_CreatesThenUpdates_PerOrganization()
    {
        var factory = TestSupport.NewFactory("parts-seed");
        var seed = CanonicalSeed();
        Assert.NotEmpty(seed.Templates!);
        Assert.NotEmpty(seed.SparePartsPolicies!);

        var first = Value(await Controller(factory, "org-a").Import(seed, null, default));
        Assert.Empty(first.Rejected);
        Assert.Equal((2, 0), (first.Suppliers.Created, first.Suppliers.Updated));
        Assert.Equal(seed.Templates!.Count, first.Templates.Created);
        Assert.Equal(seed.SparePartsPolicies!.Count, first.SparePartsPolicies.Created);

        var again = Value(await Controller(factory, "org-a").Import(seed, null, default));
        Assert.Equal(seed.Templates!.Count, again.Templates.Updated);
        Assert.Equal(0, again.Templates.Created);

        // Another organization imports the same ids independently and does not see org-a's catalogue before that.
        Assert.Empty(Value(await Controller(factory, "org-b").ListAssetTemplates(default)));
        Assert.Equal(seed.Templates!.Count, Value(await Controller(factory, "org-b").Import(seed, null, default)).Templates.Created);

        var templates = Value(await Controller(factory, "org-a").ListAssetTemplates(default));
        Assert.Equal(seed.Templates!.Count, templates.Count);
        var root = templates.Single(t => t.Id == "tmpl-base-hardware");
        Assert.Equal("Generic OEM", root.FixedFields!.Value.GetProperty("manufacturer").GetString());
        Assert.Equal(JsonValueKind.Array, root.InstanceSpecificFieldsSchema!.Value.ValueKind);

        var policy = Value(await Controller(factory, "org-a").GetSparePartPolicy("sp-101", default));
        // ceil(6 × 0.3333) = 2, within the upper bounds (2 units, 8000 / 2850 = 2).
        Assert.Equal(2, policy.RequiredSparesCalculated);
        Assert.Equal(new[] { "prt-ser-102" }, policy.AlternatePartIds);
    }

    [Fact]
    public void SparePartRequirement_FollowsTheFormerBffFormula()
    {
        static int Required(SparePartPolicy p) => SparePartPolicyDto.Calculate(p).Required;
        Assert.Equal(4, Required(new SparePartPolicy { ActiveMachinesInProduction = 10, FractionalRatio = 0.34 }));
        // minQuantity 2.5 × 1.25 = 3.13 → at least 4.
        var scaled = new SparePartPolicy { ActiveMachinesInProduction = 1, FractionalRatio = 0.1, MinQuantity = 2.5, MinQuantityScalar = 1.25 };
        Assert.Equal((3.13, 4), SparePartPolicyDto.Calculate(scaled));
        Assert.Equal(3, Required(new SparePartPolicy { ActiveMachinesInProduction = 10, FractionalRatio = 1, UpperBoundQuantity = 3 }));
        Assert.Equal(2, Required(new SparePartPolicy { ActiveMachinesInProduction = 10, FractionalRatio = 1, UpperBoundCostEur = 250, UnitPriceEur = 100 }));
        Assert.Equal(1, Required(new SparePartPolicy { ActiveMachinesInProduction = 0, FractionalRatio = 0.5 }));
    }

    [Fact]
    public async Task Suppliers_AreTenantScoped_AndSharedEntriesAreReadOnlyForTenants()
    {
        var factory = TestSupport.NewFactory("parts-suppliers");
        var shared = Value(await Controller(factory, null).CreateSupplier(new InventorySupplierDto { Id = "supp-shared", Name = "Shared Ltd" }, default));
        Assert.Null(shared.OrganizationId);

        var own = Value(await Controller(factory, "org-a").CreateSupplier(new InventorySupplierDto { Name = "Org A Supplies" }, default));
        Assert.Equal("org-a", own.OrganizationId);
        Assert.StartsWith("supp-", own.Id);

        // Another tenant may reuse org-a's id (it is not revealed), but not a shared one.
        Assert.Equal(StatusCodes.Status201Created, Status(await Controller(factory, "org-b").CreateSupplier(new InventorySupplierDto { Id = own.Id, Name = "B" }, default)));
        Assert.Equal(StatusCodes.Status409Conflict, Status(await Controller(factory, "org-b").CreateSupplier(new InventorySupplierDto { Id = "supp-shared", Name = "B" }, default)));

        Assert.Equal(new[] { "Org A Supplies", "Shared Ltd" }, Value(await Controller(factory, "org-a").ListSuppliers(default)).Select(s => s.Name));
        Assert.Equal(StatusCodes.Status403Forbidden, Status(await Controller(factory, "org-a").UpdateSupplier("supp-shared", new InventorySupplierDto { Name = "Hijack" }, default)));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await Controller(factory, "org-a").DeleteSupplier("supp-shared", default)).StatusCode);

        var updated = Value(await Controller(factory, "org-a").UpdateSupplier(own.Id!, new InventorySupplierDto { Name = "Org A Supplies GmbH", LeadTimeDays = 3 }, default));
        Assert.Equal(3, updated.LeadTimeDays);
        Assert.IsType<NoContentResult>(await Controller(factory, "org-a").DeleteSupplier(own.Id!, default));
        Assert.Equal("B", Value(await Controller(factory, "org-b").GetSupplier(own.Id!, default)).Name);

        Assert.Equal(StatusCodes.Status403Forbidden, Status(await Controller(factory, TenantScopeMiddleware.NoOrganizationSentinel)
            .CreateSupplier(new InventorySupplierDto { Name = "Nobody" }, default)));
    }

    [Fact]
    public async Task AssetTemplates_CheckInheritance_MergeFixedFields_AndProtectParents()
    {
        var factory = TestSupport.NewFactory("parts-templates");
        JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();
        var parent = Value(await Controller(factory, "org-a").CreateAssetTemplate(new InventoryAssetTemplateDto
        {
            Id = "tmpl-root",
            Name = "Root",
            FixedFields = Json("""{"manufacturer":"OEM","basePriceEur":10}""")
        }, default));
        Assert.Equal("Hardware", parent.TopLevelCategory);
        Assert.Equal(2, parent.InstanceSpecificFieldsSchema!.Value.GetArrayLength());

        Assert.Equal(StatusCodes.Status400BadRequest, Status(await Controller(factory, "org-a").CreateAssetTemplate(
            new InventoryAssetTemplateDto { Name = "Orphan", ExtendsTemplateId = "tmpl-missing" }, default)));
        var child = Value(await Controller(factory, "org-a").CreateAssetTemplate(
            new InventoryAssetTemplateDto { Name = "Servo Drive", ExtendsTemplateId = "tmpl-root", TopLevelCategory = "software" }, default));
        Assert.StartsWith("tmpl-servo-drive-", child.Id);
        Assert.Equal("Software", child.TopLevelCategory);

        // A cycle is refused; fixed fields merge key by key.
        Assert.Equal(StatusCodes.Status400BadRequest, Status(await Controller(factory, "org-a").UpdateAssetTemplate(
            "tmpl-root", new InventoryAssetTemplateDto { ExtendsTemplateId = child.Id }, default)));
        var patched = Value(await Controller(factory, "org-a").UpdateAssetTemplate(
            "tmpl-root", new InventoryAssetTemplateDto { FixedFields = Json("""{"basePriceEur":12}""") }, default));
        Assert.Equal("OEM", patched.FixedFields!.Value.GetProperty("manufacturer").GetString());
        Assert.Equal(12, patched.FixedFields!.Value.GetProperty("basePriceEur").GetInt32());
        Assert.Equal("Root", patched.Name);

        Assert.IsType<ConflictObjectResult>(await Controller(factory, "org-a").DeleteAssetTemplate("tmpl-root", default));
        Assert.IsType<NotFoundResult>(await Controller(factory, "org-b").DeleteAssetTemplate(child.Id!, default));
        Assert.IsType<NoContentResult>(await Controller(factory, "org-a").DeleteAssetTemplate(child.Id!, default));
        Assert.IsType<NoContentResult>(await Controller(factory, "org-a").DeleteAssetTemplate("tmpl-root", default));
    }

    [Fact]
    public async Task SparePartPolicies_OfBackendInventoryItems_ReportStockAndCoverage_WithinTheTenant()
    {
        var factory = TestSupport.NewFactory("parts-coverage");
        var stock = new HardwareComponent { Id = Guid.NewGuid(), Name = "Valve stock", IsStockItem = true, StockQuantity = 1, EquipmentStatus = "InStorage", OrganizationId = "org-a" };
        var alternative = new HardwareComponent { Id = Guid.NewGuid(), Name = "Old valve", EquipmentStatus = "InStorage", OrganizationId = "org-a" };
        var installed = new HardwareComponent { Id = Guid.NewGuid(), Name = "Installed valve", EquipmentStatus = "InMachine", OrganizationId = "org-a" };
        var foreign = new HardwareComponent { Id = Guid.NewGuid(), Name = "B's valve", IsStockItem = true, StockQuantity = 9, EquipmentStatus = "InStorage", OrganizationId = "org-b" };
        await using (var db = factory.CreateDbContext())
        {
            db.InventoryItems.AddRange(stock, alternative, installed, foreign);
            await db.SaveChangesAsync();
        }

        SparePartPolicyDto Policy(string key, Guid part, params Guid[] alternates) => new()
        {
            Id = key,
            MachineId = "L01-OP010",
            PartId = part.ToString(),
            FractionalRatio = 0.5,
            ActiveMachinesInProduction = 4,
            UnitPriceEur = 100m,
            AlternatePartIds = alternates.Select(a => a.ToString()).ToList()
        };
        var import = new PartsCatalogueImportDto
        {
            SparePartsPolicies = new()
            {
                Policy("sp-covered", stock.Id, alternative.Id),
                Policy("sp-critical", installed.Id),
                Policy("sp-foreign", foreign.Id),
                new SparePartPolicyDto { Id = "sp-bff-part", MachineId = "L01", PartId = "prt-ser-101", FractionalRatio = 1, ActiveMachinesInProduction = 1 }
            }
        };
        Assert.Empty(Value(await Controller(factory, "org-a").Import(import, null, default)).Rejected);

        var policies = Value(await Controller(factory, "org-a").ListSparePartPolicies(null, null, default)).ToDictionary(p => p.Id!);
        Assert.Equal((1, 1, "covered", 100m), (policies["sp-covered"].OnHandSpares, policies["sp-covered"].AlternativeSparesAvailable,
            policies["sp-covered"].CoverageStatus, policies["sp-covered"].TotalHoldingValuationEur));
        Assert.Equal("critical", policies["sp-critical"].CoverageStatus);
        // Another tenant's inventory item and a part outside the backend inventory carry no stock fields.
        Assert.Null(policies["sp-foreign"].CoverageStatus);
        Assert.Null(policies["sp-bff-part"].OnHandSpares);
        Assert.Equal(1, policies["sp-bff-part"].RequiredSparesCalculated);
    }

    [Fact]
    public void Writes_RequireComponentManagement_ReadsAnAuthenticatedCaller()
    {
        Assert.Contains(typeof(PartsCatalogueController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>(), a => a.Policy == null);
        foreach (var method in typeof(PartsCatalogueController).GetMethods().Where(m => m.DeclaringType == typeof(PartsCatalogueController)))
        {
            var isWrite = method.GetCustomAttributes(true).OfType<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>().Any(a => !a.HttpMethods.Contains("GET"));
            var policies = method.GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Select(a => a.Policy).ToList();
            if (isWrite) Assert.Contains(AuthorizationPolicies.ComponentManagement, policies);
        }
    }
}
