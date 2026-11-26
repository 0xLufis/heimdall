namespace Heimdall.Backend.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Inventory;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

public class TestDbContextFactory : IDbContextFactory<AppDbContext>
{
    private readonly DbContextOptions<AppDbContext> _options;

    public TestDbContextFactory(DbContextOptions<AppDbContext> options)
    {
        _options = options;
    }

    public AppDbContext CreateDbContext() => new AppDbContext(_options);
    public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppDbContext(_options));
}

public class InventoryFilterAndDomainEndpointsTests
{
    private AppDbContext CreateInMemoryDbContext(string dbName)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(databaseName: dbName)
            .Options;
        return new AppDbContext(options);
    }

    private ICacheService CreateCacheService()
    {
        return new FakeMemoryCacheService();
    }

    [Fact]
    public async Task InventoryFilter_ReturnsPaginatedAndCalculatedKpis()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        // Seed assets
        context.InventoryItems.Add(new HardwareComponent
        {
            Id = Guid.NewGuid(),
            Name = "Spindle Motor 15kW",
            DisplayName = "CNC Spindle",
            SerialNumber = "SN-SPINDLE-01",
            EquipmentStatus = "InMachine",
            CostInHUF = 1500000m,
            IsStockItem = false,
            Technology = "Assembly"
        });
        context.InventoryItems.Add(new HardwareComponent
        {
            Id = Guid.NewGuid(),
            Name = "Servo Motor 5kW",
            DisplayName = "Robot Axis 1",
            SerialNumber = "SN-SERVO-02",
            EquipmentStatus = "InStorage",
            CostInHUF = 500000m,
            IsStockItem = true,
            StockQuantity = 2,
            MinStockThreshold = 5,
            Technology = "Robotics"
        });
        context.InventoryItems.Add(new SoftwareAsset
        {
            Id = Guid.NewGuid(),
            Name = "TwinCAT PLC Runtime",
            DisplayName = "TwinCAT 3.1",
            EquipmentStatus = "InMachine",
            CostInHUF = 300000m,
            IsStockItem = false,
            Technology = "Controls"
        });
        await context.SaveChangesAsync();

        var assetRepo = new AssetRepository(context);
        var controllerRepo = new ControllerRepository(context);
        var cache = CreateCacheService();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

        var controller = new InventoryController(assetRepo, controllerRepo, cache, factory);

        // Act: Filter query
        var req = new InventoryFilterRequest
        {
            Query = "Spindle",
            Page = 1,
            PageSize = 10
        };

        var actionResult = await controller.FilterInventoryGet(req, CancellationToken.None);
        var okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        var result = Assert.IsType<InventoryFilterResultDto>(okResult.Value);

        Assert.Equal(1, result.TotalCount);
        Assert.Single(result.Items);
        Assert.Equal("Spindle Motor 15kW", result.Items[0].Name);
        Assert.Equal(3, result.Kpis.TotalGlobalCount);
        Assert.Equal(2, result.Kpis.TotalGlobalHardware);
        Assert.Equal(1, result.Kpis.TotalGlobalSoftware);
        Assert.Equal(2, result.Kpis.InMachine);
        Assert.Equal(1, result.Kpis.InStorage);
        Assert.Equal(1, result.Kpis.LowStockCount);
    }

    [Fact]
    public async Task StationComponentTree_ReturnsStronglyTypedDto()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        var stationId = Guid.NewGuid();
        var station = new Machine
        {
            Id = stationId,
            Name = "OP10-LoadStation",
            DisplayName = "Station OP10",
            CustomIdentifier = "LINE1-OP10",
            MachineType = "Assembly",
            GroupId = "Line 1"
        };
        context.Machines.Add(station);

        var part = new HardwareComponent
        {
            Id = Guid.NewGuid(),
            Name = "Gripper Arm",
            MachineId = stationId,
            EquipmentStatus = "InMachine"
        };
        context.InventoryItems.Add(part);
        await context.SaveChangesAsync();

        var assetRepo = new AssetRepository(context);
        var controllerRepo = new ControllerRepository(context);
        var cache = CreateCacheService();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

        var controller = new InventoryController(assetRepo, controllerRepo, cache, factory);

        var actionResult = await controller.GetStationTree(stationId);
        var okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        var dto = Assert.IsType<StationComponentTreeDto>(okResult.Value);

        Assert.Equal(stationId, dto.StationId);
        Assert.Equal("OP10-LoadStation", dto.StationName);
        Assert.Single(dto.InstalledParts);
        Assert.Equal("Gripper Arm", dto.InstalledParts[0].Name);
    }

    [Fact]
    public async Task MachineGroupController_PerformsCrud()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        var repo = new MachineGroupRepository(context);
        var controller = MachineGroupWriteScopeTests.ControllerFor(repo);

        // Create
        var newGroup = new Heimdall.Backend.Api.Dtos.MachineGroupWriteDto
        {
            Name = "Battery EOL Assembly Line",
            Description = "Automated high voltage test cells",
            Color = "#3b82f6"
        };

        var createResult = await controller.Create(newGroup, CancellationToken.None);
        var created = Assert.IsType<CreatedAtActionResult>(createResult.Result);
        var createdGroup = Assert.IsType<Heimdall.Backend.Api.Dtos.MachineGroupDto>(created.Value);
        Assert.NotEqual(Guid.Empty, createdGroup.Id);

        // Read All
        var getAllResult = await controller.GetAll(CancellationToken.None);
        var okList = Assert.IsType<OkObjectResult>(getAllResult.Result);
        var list = Assert.IsType<List<Heimdall.Backend.Api.Dtos.MachineGroupDto>>(okList.Value);
        Assert.Single(list);

        // Update
        newGroup.Description = "Updated line description";
        var updateResult = await controller.Update(createdGroup.Id, newGroup, CancellationToken.None);
        var okUpdate = Assert.IsType<OkObjectResult>(updateResult.Result);
        var updated = Assert.IsType<Heimdall.Backend.Api.Dtos.MachineGroupDto>(okUpdate.Value);
        Assert.Equal("Updated line description", updated.Description);

        // Delete
        var delResult = await controller.Delete(createdGroup.Id, CancellationToken.None);
        Assert.IsType<NoContentResult>(delResult);

        var emptyListResult = await controller.GetAll(CancellationToken.None);
        var emptyList = Assert.IsType<List<Heimdall.Backend.Api.Dtos.MachineGroupDto>>(((OkObjectResult)emptyListResult.Result!).Value);
        Assert.Empty(emptyList);
    }

    [Fact]
    public async Task TechnicianController_CreateRule_RefusesUnknownTechnicians_InsteadOfCreatingAccounts()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);
        context.AuthUsers.Add(new AuthUser { Id = "tech-known", Name = "Known", Email = "k@heimdall.local", Role = HeimdallRoles.Technician });
        await context.SaveChangesAsync();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
        var controller = new TechnicianController(new TechnicianRepository(context), factory).As(TestSupport.PlatformAdmin());

        var unknown = await controller.CreateRule(new TechnicianRuleWriteDto
        {
            Name = "Escalation",
            TechnicianId = "tech-new",
            TechnicianName = "Mallory",
            TechnicianEmail = "m@evil",
            ScopeType = "technology",
            TargetId = "Robotics"
        }, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(unknown.Result);
        var unknownBackup = await controller.CreateRule(new TechnicianRuleWriteDto
        {
            Name = "Escalation",
            TechnicianId = "tech-known",
            BackupTechnicianId = "tech-ghost",
            ScopeType = "technology",
            TargetId = "Robotics"
        }, CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(unknownBackup.Result);

        await using var check = factory.CreateDbContext();
        Assert.Equal(new[] { "tech-known" }, await check.AuthUsers.Select(u => u.Id).ToArrayAsync());
        Assert.Empty(await check.TechnicianRules.ToListAsync());
    }

    [Fact]
    public async Task TechnicianController_Candidates_OnAnEmptyDirectory_InventNobody()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
        var controller = new TechnicianController(new TechnicianRepository(context), factory);

        var result = await controller.GetCandidates(role: null, search: null, CancellationToken.None);
        var candidates = Assert.IsType<List<TechnicianCandidateDto>>(((OkObjectResult)result.Result!).Value);

        Assert.Empty(candidates);
        await using var check = factory.CreateDbContext();
        Assert.Empty(check.AuthUsers);
    }

    [Fact]
    public async Task TechnicianController_ManagesRulesAbsencesAndCandidates()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        context.AuthUsers.Add(new AuthUser
        {
            Id = "tech-alice",
            Name = "Alice Smith",
            Email = "alice@heimdall.local",
            Role = HeimdallRoles.Technician
        });
        await context.SaveChangesAsync();

        var repo = new TechnicianRepository(context);
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);
        var controller = new TechnicianController(repo, factory).As(TestSupport.PlatformAdmin());

        // 1. Create Rule
        var rule = new TechnicianRuleWriteDto
        {
            Name = "Robotics Escalation",
            TechnicianId = "tech-alice",
            TechnicianName = "Alice Smith",
            ScopeType = "technology",
            TargetId = "Robotics"
        };
        var createRuleResult = await controller.CreateRule(rule, CancellationToken.None);
        var createdRule = Assert.IsType<TechnicianRule>(((CreatedAtActionResult)createRuleResult.Result!).Value);
        Assert.NotEqual(Guid.Empty, createdRule.Id);

        // 2. Create Absence
        var absence = new ShiftAbsenceWriteDto
        {
            TechnicianId = "tech-alice",
            TechnicianName = "Alice Smith",
            Reason = "Vacation",
            StartDate = DateTimeOffset.UtcNow.AddHours(-1),
            EndDate = DateTimeOffset.UtcNow.AddDays(2),
            Active = true
        };
        var createAbsenceResult = await controller.CreateAbsence(absence, CancellationToken.None);
        var createdAbsence = Assert.IsType<ShiftAbsence>(((CreatedAtActionResult)createAbsenceResult.Result!).Value);
        Assert.NotEqual(Guid.Empty, createdAbsence.Id);

        // 3. Query Candidates (should indicate Alice is OutOfOffice and has 1 assigned rule)
        var candidatesResult = await controller.GetCandidates(role: null, search: "Alice", CancellationToken.None);
        var candidates = Assert.IsType<List<TechnicianCandidateDto>>(((OkObjectResult)candidatesResult.Result!).Value);
        Assert.Single(candidates);
        Assert.Equal("Alice Smith", candidates[0].Name);
        Assert.True(candidates[0].IsOutOfOffice);
        Assert.Equal(1, candidates[0].AssignedRulesCount);
    }

    [Fact]
    public async Task InventoryGetItem_ReturnsItem_WhenExists()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        var itemId = Guid.NewGuid();
        var item = new HardwareComponent
        {
            Id = itemId,
            Name = "TEST-SPINDLE",
            DisplayName = "Test Spindle Motor",
            StockQuantity = 10,
            SerialNumber = "SN-12345",
            Technology = "Robotics"
        };
        context.InventoryItems.Add(item);
        await context.SaveChangesAsync();

        var assetRepo = new AssetRepository(context);
        var controllerRepo = new ControllerRepository(context);
        var cache = CreateCacheService();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

        var controller = new InventoryController(assetRepo, controllerRepo, cache, factory);

        // Act
        var result = await controller.GetItem(itemId);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var returnedItem = Assert.IsAssignableFrom<BaseInventoryItem>(okResult.Value);
        Assert.Equal(itemId, returnedItem.Id);
        Assert.Equal("TEST-SPINDLE", returnedItem.Name);
        Assert.Equal("Test Spindle Motor", returnedItem.DisplayName);
    }

    [Fact]
    public async Task InventoryGetItem_ReturnsNotFound_WhenDoesNotExist()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        var assetRepo = new AssetRepository(context);
        var controllerRepo = new ControllerRepository(context);
        var cache = CreateCacheService();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

        var controller = new InventoryController(assetRepo, controllerRepo, cache, factory);

        // Act
        var result = await controller.GetItem(Guid.NewGuid());

        // Assert
        Assert.IsType<NotFoundResult>(result.Result);
    }

    [Fact]
    public async Task InventoryUpdateItem_UpdatesProperties_AndPersists()
    {
        var dbName = Guid.NewGuid().ToString();
        using var context = CreateInMemoryDbContext(dbName);

        var itemId = Guid.NewGuid();
        var item = new HardwareComponent
        {
            Id = itemId,
            Name = "TEST-ORIGINAL",
            DisplayName = "Original Name",
            StockQuantity = 5,
            StorageLocation = "Bin A",
            SerialNumber = "SN-001",
            Technology = "Controls"
        };
        context.InventoryItems.Add(item);
        await context.SaveChangesAsync();

        var assetRepo = new AssetRepository(context);
        var controllerRepo = new ControllerRepository(context);
        var cache = CreateCacheService();
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(dbName).Options);

        var controller = new InventoryController(assetRepo, controllerRepo, cache, factory);

        // Act
        var payloadJson = System.Text.Json.JsonDocument.Parse("""
        {
            "name": "TEST-UPDATED",
            "displayName": "Updated Name",
            "quantity": 25,
            "storageLocation": "Bin B-99",
            "serialNumber": "SN-002-MOD",
            "technology": "Robotics"
        }
        """).RootElement;

        var result = await controller.UpdateItem(itemId, payloadJson);

        // Assert
        var okResult = Assert.IsType<OkObjectResult>(result.Result);
        var updatedItem = Assert.IsAssignableFrom<BaseInventoryItem>(okResult.Value);
        Assert.Equal("TEST-UPDATED", updatedItem.Name);
        Assert.Equal("Updated Name", updatedItem.DisplayName);
        Assert.Equal(25, updatedItem.StockQuantity);
        Assert.Equal("Bin B-99", updatedItem.StorageLocation);
        Assert.Equal("SN-002-MOD", updatedItem.SerialNumber);
        Assert.Equal("Robotics", updatedItem.Technology);

        // Check DB persistence directly
        using var verifyContext = CreateInMemoryDbContext(dbName);
        var fromDb = await verifyContext.InventoryItems.FindAsync(itemId);
        Assert.NotNull(fromDb);
        Assert.Equal("TEST-UPDATED", fromDb.Name);
        Assert.Equal(25, fromDb.StockQuantity);
    }
}
