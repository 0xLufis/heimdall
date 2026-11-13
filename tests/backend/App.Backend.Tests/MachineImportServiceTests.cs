using App.Backend.Api.Dtos;
using App.Backend.Api.Services.Inventory;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Tests;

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

    [Fact]
    public void Endpoint_IsPostMachineImport_UnderComponentManagement()
    {
        var method = typeof(App.Backend.Api.Controllers.V1.InventoryController).GetMethod(nameof(App.Backend.Api.Controllers.V1.InventoryController.ImportMachines))!;
        var post = method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.HttpPostAttribute), true).Cast<Microsoft.AspNetCore.Mvc.HttpPostAttribute>().Single();
        Assert.Equal("machine-import", post.Template);
        Assert.Contains(method.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), true)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>(), a => a.Policy == App.Contracts.Security.AuthorizationPolicies.ComponentManagement);
    }
}
