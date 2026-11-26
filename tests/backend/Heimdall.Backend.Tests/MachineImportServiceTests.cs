using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services.Inventory;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Backend machine import: machines and parts created in the caller's organisation, idempotent by
/// external id, dry-run preview without writes, validation before any write, tenant isolation.
/// </summary>
public sealed class MachineImportServiceTests
{
    private readonly DbContextOptions<AppDbContext> _options =
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"machine-import-{Guid.NewGuid():N}").Options;

    private AppDbContext Db(string? organization) => new(_options) { CurrentOrganizationId = organization };

    private static MachineImportRequestDto Request(bool dryRun = false) => new()
    {
        DryRun = dryRun,
        Source = "erp",
        Machines =
        {
            new MachineImportMachineDto
            {
                ExternalId = "EQ-1001",
                Name = "CNC Mill 7",
                MachineType = "CNC",
                Parts =
                {
                    new MachineImportPartDto
                    {
                        ExternalId = "BOM-10", Name = "IPC C6030", Manufacturer = "Beckhoff", ModelNumber = "C6030-0060", SerialNumber = "SN-1",
                        Children =
                        {
                            new MachineImportPartDto { ExternalId = "BOM-10.1", Name = "SSD 256 GB" },
                            new MachineImportPartDto { ExternalId = "BOM-10.2", Name = "TwinCAT 3 PLC", Category = "software", Version = "3.1.4026" }
                        }
                    },
                    new MachineImportPartDto { ExternalId = "BOM-20", Name = "Proximity sensor", Quantity = 4 }
                }
            }
        }
    };

    [Fact]
    public async Task Import_CreatesMachinePartsAndSlots_InTheCallersOrganisation()
    {
        await using (var seed = Db(null))
        {
            seed.Manufacturers.Add(new Manufacturer { Id = Guid.NewGuid(), Name = "Beckhoff" });
            await seed.SaveChangesAsync();
        }

        MachineImportResultDto result;
        await using (var db = Db("org-a"))
        {
            result = await new MachineImportService(db).ImportAsync(Request(), "org-a", CancellationToken.None);
        }

        Assert.Equal(1, result.MachinesCreated);
        Assert.Equal(4, result.PartsCreated);
        var machineId = result.Machines[0].MachineId!.Value;

        await using var check = Db("org-a");
        var machine = await check.InventoryItems.OfType<Machine>().SingleAsync();
        Assert.Equal("EQ-1001", machine.ExternalId);
        Assert.Equal("EQ-1001", machine.CustomIdentifier);
        Assert.Equal("org-a", machine.OrganizationId);

        var parts = await check.InventoryItems.Where(i => i.MachineId == machineId).ToListAsync();
        Assert.Equal(4, parts.Count);
        Assert.All(parts, p => Assert.Equal("InMachine", p.EquipmentStatus));
        var ipc = Assert.IsType<HardwareComponent>(parts.Single(p => p.ExternalId == "BOM-10"));
        Assert.NotNull(ipc.ManufacturerId);
        Assert.Equal("C6030-0060", ipc.ModelNumber);
        var runtime = Assert.IsType<SoftwareAsset>(parts.Single(p => p.ExternalId == "BOM-10.2"));
        Assert.Equal(ipc.Id, runtime.ParentId);
        Assert.Equal("3.1.4026", runtime.Version);
        var sensors = parts.Single(p => p.ExternalId == "BOM-20");
        Assert.True(sensors.IsStockItem);
        Assert.Equal(4, sensors.StockQuantity);

        // Top-level parts get component slots holding them.
        var slots = await check.MachineComponents.Where(c => c.MachineId == machineId).ToListAsync();
        Assert.Equal(new[] { "BOM-10", "BOM-20" }, slots.Select(s => s.FunctionalSlotIdentifier).OrderBy(s => s));
        Assert.Equal(ipc.Id, slots.Single(s => s.FunctionalSlotIdentifier == "BOM-10").CurrentPartId);
    }

    [Fact]
    public async Task Import_IsIdempotent_AndUpdatesChangedFields()
    {
        await using (var db = Db("org-a"))
        {
            await new MachineImportService(db).ImportAsync(Request(), "org-a", CancellationToken.None);
        }

        MachineImportResultDto again;
        await using (var db = Db("org-a"))
        {
            again = await new MachineImportService(db).ImportAsync(Request(), "org-a", CancellationToken.None);
        }
        Assert.Equal(0, again.MachinesCreated + again.PartsCreated + again.MachinesUpdated + again.PartsUpdated);
        Assert.Equal(1, again.MachinesUnchanged);
        Assert.Equal(4, again.PartsUnchanged);

        var changed = Request();
        changed.Machines[0].Name = "CNC Mill 7 (retrofit)";
        changed.Machines[0].Parts[0].SerialNumber = "SN-2";
        MachineImportResultDto update;
        await using (var db = Db("org-a"))
        {
            update = await new MachineImportService(db).ImportAsync(changed, "org-a", CancellationToken.None);
        }
        Assert.Equal(1, update.MachinesUpdated);
        Assert.Equal(1, update.PartsUpdated);

        await using var check = Db("org-a");
        Assert.Equal(1, await check.InventoryItems.OfType<Machine>().CountAsync());
        Assert.Equal(5, await check.InventoryItems.CountAsync());
        Assert.Equal("SN-2", (await check.InventoryItems.SingleAsync(i => i.ExternalId == "BOM-10")).SerialNumber);
        Assert.Equal(2, await check.MachineComponents.CountAsync());
    }

    [Fact]
    public async Task DryRun_ReportsTheSamePlan_WithoutWriting()
    {
        MachineImportResultDto preview;
        await using (var db = Db("org-a"))
        {
            preview = await new MachineImportService(db).ImportAsync(Request(dryRun: true), "org-a", CancellationToken.None);
        }

        Assert.True(preview.DryRun);
        Assert.Equal(1, preview.MachinesCreated);
        Assert.Equal(4, preview.PartsCreated);
        Assert.Null(preview.Machines[0].MachineId);
        Assert.Equal("BOM-10", preview.Machines[0].Parts[1].ParentExternalId);
        await using var check = Db(null);
        Assert.Empty(await check.InventoryItems.ToListAsync());
        Assert.Empty(await check.MachineComponents.ToListAsync());
    }

    [Fact]
    public async Task SameExternalIds_InAnotherOrganisation_AreSeparateMachines()
    {
        await using (var db = Db("org-a")) await new MachineImportService(db).ImportAsync(Request(), "org-a", CancellationToken.None);
        MachineImportResultDto other;
        await using (var db = Db("org-b")) other = await new MachineImportService(db).ImportAsync(Request(), "org-b", CancellationToken.None);

        Assert.Equal(1, other.MachinesCreated);
        await using var check = Db(null);
        Assert.Equal(2, await check.InventoryItems.OfType<Machine>().CountAsync());
        await using var tenantB = Db("org-b");
        Assert.All(await tenantB.InventoryItems.ToListAsync(), i => Assert.Equal("org-b", i.OrganizationId));
    }

    [Fact]
    public void Validation_ListsEveryProblem()
    {
        var bad = Request();
        bad.Machines.Add(new MachineImportMachineDto { ExternalId = "EQ-1001", Name = "" });
        bad.Machines[0].Parts.Add(new MachineImportPartDto { ExternalId = "BOM-10", Name = "dup", Category = "Firmware", Quantity = 0 });
        bad.Machines[0].Parts[0].Children[0].Children.Add(new MachineImportPartDto { ExternalId = "x", Name = "too deep" });

        var problems = new MachineImportService(Db(null)).Validate(bad);

        Assert.Contains(problems, p => p.StartsWith("machines[1].externalId") && p.Contains("more than once"));
        Assert.Contains(problems, p => p.StartsWith("machines[1].name"));
        Assert.Contains(problems, p => p.StartsWith("machines[0].parts[2].externalId"));
        Assert.Contains(problems, p => p.StartsWith("machines[0].parts[2].category"));
        Assert.Contains(problems, p => p.StartsWith("machines[0].parts[2].quantity"));
        Assert.Contains(problems, p => p.Contains("children[0].children"));
        Assert.NotEmpty(new MachineImportService(Db(null)).Validate(new MachineImportRequestDto()));
    }

    [Fact]
    public async Task ChangingAPartBetweenHardwareAndSoftware_IsRefused()
    {
        await using (var db = Db("org-a")) await new MachineImportService(db).ImportAsync(Request(), "org-a", CancellationToken.None);
        var changed = Request();
        changed.Machines[0].Parts[1].Category = "Software";

        await using var again = Db("org-a");
        await Assert.ThrowsAsync<ArgumentException>(() => new MachineImportService(again).ImportAsync(changed, "org-a", CancellationToken.None));
    }

    private async Task<Guid> SeedMachineAsync(string organization, string? externalId = null, string name = "Seeded OP10")
    {
        var id = Guid.NewGuid();
        await using var seed = Db(null);
        seed.InventoryItems.Add(new Machine { Id = id, Name = name, CustomIdentifier = "OP10", OrganizationId = organization, ExternalId = externalId });
        await seed.SaveChangesAsync();
        return id;
    }

    private static MachineImportRequestDto Targeting(Guid machineId, bool dryRun = false, string name = "")
    {
        var request = Request(dryRun);
        request.Machines[0].MachineId = machineId;
        request.Machines[0].Name = name;
        return request;
    }

    [Fact]
    public async Task MachineId_ImportsIntoAnExistingMachineWithoutExternalId_AndAdoptsTheExternalId()
    {
        var machineId = await SeedMachineAsync("org-a");

        MachineImportResultDto preview;
        await using (var db = Db("org-a")) preview = await new MachineImportService(db).ImportAsync(Targeting(machineId, dryRun: true), "org-a", CancellationToken.None);
        Assert.Equal(0, preview.MachinesCreated);
        Assert.Equal(1, preview.MachinesUpdated);
        Assert.Equal(machineId, preview.Machines[0].MachineId);
        Assert.Equal(MachineImportService.MatchedByMachineId, preview.Machines[0].MatchedBy);
        Assert.True(preview.Machines[0].ExternalIdAdopted);
        Assert.Equal("Seeded OP10", preview.Machines[0].Name);
        await using (var check = Db("org-a")) Assert.Null((await check.InventoryItems.OfType<Machine>().SingleAsync()).ExternalId);

        MachineImportResultDto result;
        await using (var db = Db("org-a")) result = await new MachineImportService(db).ImportAsync(Targeting(machineId), "org-a", CancellationToken.None);
        Assert.Equal(4, result.PartsCreated);
        await using (var check = Db("org-a"))
        {
            var machine = await check.InventoryItems.OfType<Machine>().SingleAsync();
            Assert.Equal("EQ-1001", machine.ExternalId);
            Assert.Equal("Seeded OP10", machine.Name); // no name in the request: kept
            Assert.Equal("OP10", machine.CustomIdentifier);
            Assert.Equal(4, await check.InventoryItems.CountAsync(i => i.MachineId == machineId));
        }

        // From now on the plain external-id import finds it: nothing is duplicated.
        MachineImportResultDto again;
        await using (var db = Db("org-a"))
        {
            var byExternalId = Request();
            byExternalId.Machines[0].Name = "Seeded OP10";
            again = await new MachineImportService(db).ImportAsync(byExternalId, "org-a", CancellationToken.None);
        }
        Assert.Equal(MachineImportService.MatchedByExternalId, again.Machines[0].MatchedBy);
        Assert.False(again.Machines[0].ExternalIdAdopted);
        Assert.Equal(0, again.MachinesCreated);
        Assert.Equal(4, again.PartsUnchanged);
    }

    [Fact]
    public async Task MachineId_OfAnotherOrganisation_IsNotFound()
    {
        var foreign = await SeedMachineAsync("org-b");
        await using var db = Db("org-a");
        var ex = await Assert.ThrowsAsync<MachineImportTargetException>(() => new MachineImportService(db).ImportAsync(Targeting(foreign, dryRun: true), "org-a", CancellationToken.None));
        Assert.Equal(MachineImportTargetProblem.NotFound, ex.Problem);
    }

    [Fact]
    public async Task MachineId_WithADifferentExternalId_OrAnExternalIdTakenByAnotherMachine_Conflicts()
    {
        var other = await SeedMachineAsync("org-a", externalId: "EQ-OTHER");
        await using (var db = Db("org-a"))
        {
            var ex = await Assert.ThrowsAsync<MachineImportTargetException>(() => new MachineImportService(db).ImportAsync(Targeting(other), "org-a", CancellationToken.None));
            Assert.Equal(MachineImportTargetProblem.ExternalIdConflict, ex.Problem);
        }

        await using (var db = Db("org-a")) await new MachineImportService(db).ImportAsync(Request(), "org-a", CancellationToken.None); // EQ-1001 now exists
        var bare = await SeedMachineAsync("org-a");
        await using (var db = Db("org-a"))
        {
            var ex = await Assert.ThrowsAsync<MachineImportTargetException>(() => new MachineImportService(db).ImportAsync(Targeting(bare, dryRun: true), "org-a", CancellationToken.None));
            Assert.Equal(MachineImportTargetProblem.ExternalIdConflict, ex.Problem);
        }
        await using var check = Db("org-a");
        Assert.Null((await check.InventoryItems.OfType<Machine>().SingleAsync(m => m.Id == bare)).ExternalId);
    }

    [Fact]
    public void Validation_NameIsOptionalWithMachineId_AndAMachineIdAppearsOnce()
    {
        var id = Guid.NewGuid();
        var request = Targeting(id);
        Assert.Empty(new MachineImportService(Db(null)).Validate(request));

        request.Machines.Add(new MachineImportMachineDto { ExternalId = "EQ-2", MachineId = id });
        request.Machines.Add(new MachineImportMachineDto { ExternalId = "EQ-3", MachineId = Guid.Empty });
        var problems = new MachineImportService(Db(null)).Validate(request);
        Assert.Contains(problems, p => p.StartsWith("machines[1].machineId") && p.Contains("more than once"));
        Assert.Contains(problems, p => p.StartsWith("machines[2].machineId") && p.Contains("empty"));
    }

    [Fact]
    public async Task Endpoint_AnswersNotFoundAndConflict_ForAnUnusableTargetMachine()
    {
        var taken = await SeedMachineAsync("org-a", externalId: "EQ-OTHER");
        await using var db = Db("org-a");
        var controller = new Heimdall.Backend.Api.Controllers.V1.InventoryController(new Heimdall.Infrastructure.Repositories.AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService())
            .As(TestSupport.Caller("org-a", "u-eng", Heimdall.Contracts.Security.HeimdallRoles.Technician));
        var importer = new MachineImportService(db);

        var missing = await controller.ImportMachines(Targeting(Guid.NewGuid()), importer, CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundObjectResult>(missing.Result);
        var conflict = await controller.ImportMachines(Targeting(taken), importer, CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(conflict.Result);
        Assert.Equal(1, await db.InventoryItems.CountAsync());
    }

    /// <summary>Review r9 A-9: no import into a made-up "default" organisation.</summary>
    [Fact]
    public async Task Endpoint_RefusesACallerWithoutOrganisation()
    {
        await using var db = Db(null);
        var importer = new MachineImportService(db);
        Heimdall.Backend.Api.Controllers.V1.InventoryController Controller(string? org, string? scope)
        {
            var controller = new Heimdall.Backend.Api.Controllers.V1.InventoryController(new Heimdall.Infrastructure.Repositories.AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService())
                .As(TestSupport.Caller(org, "u-eng", Heimdall.Contracts.Security.HeimdallRoles.Technician));
            if (scope != null) controller.HttpContext.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = scope;
            return controller;
        }

        var orphan = await Controller(null, Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel).ImportMachines(Targeting(Guid.NewGuid()), importer, CancellationToken.None);
        Assert.Equal(403, Assert.IsType<Microsoft.AspNetCore.Mvc.ObjectResult>(orphan.Result).StatusCode);
        var unselected = await Controller(null, null).ImportMachines(Targeting(Guid.NewGuid()), importer, CancellationToken.None);
        Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(unselected.Result);
        Assert.Equal(0, await db.InventoryItems.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public void Endpoint_IsPostMachineImport_UnderComponentManagement()
    {
        var method = typeof(Heimdall.Backend.Api.Controllers.V1.InventoryController).GetMethod(nameof(Heimdall.Backend.Api.Controllers.V1.InventoryController.ImportMachines))!;
        var post = method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), true).Cast<Microsoft.AspNetCore.Mvc.HttpPostAttribute>().Single();
        Assert.Equal("machine-import", post.Template);
        Assert.Contains(method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(), a => a.Policy == Heimdall.Contracts.Security.AuthorizationPolicies.ComponentManagement);
    }
}
