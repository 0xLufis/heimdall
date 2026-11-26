namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Machine;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Inventory)]
public class ComponentController : ControllerBase
{
    private readonly IComponentInventoryBridge _bridge;
    private readonly AppDbContext _context;

    public ComponentController(IComponentInventoryBridge bridge, AppDbContext context)
    {
        _bridge = bridge;
        _context = context;
    }

    [HttpGet("machine/{machineId}")]
    public async Task<ActionResult<List<MachineComponentDto>>> GetMachineComponents(Guid machineId)
    {
        var components = await _bridge.GetMachineComponentsAsync(machineId);
        return Ok(components);
    }

    [HttpGet("{componentId}")]
    public async Task<ActionResult<MachineComponentDto>> GetComponent(Guid componentId)
    {
        var component = await _bridge.GetComponentByIdAsync(componentId);
        if (component == null) return NotFound(new { error = $"Component '{componentId}' not found." });
        return Ok(component);
    }

    [HttpPost("assign-part")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<ComponentPartAssignmentResult>> AssignPart([FromBody] AssignPartToComponentRequestDto request)
    {
        // The swap is recorded as the caller's (part history, service journal author, usage ledger): never a body value.
        request.SwappedByUserId = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
        request.SwappedByUserName = User.Identity?.Name ?? request.SwappedByUserId;
        var result = await _bridge.AssignPartAsync(request);
        if (!result.Success)
        {
            return BadRequest(result);
        }
        return Ok(result);
    }

    [HttpGet("{componentId}/history")]
    public async Task<ActionResult<List<ComponentPartHistoryDto>>> GetComponentPartHistory(Guid componentId)
    {
        var history = await _bridge.GetComponentPartHistoryAsync(componentId);
        return Ok(history);
    }

    [HttpGet("recipes")]
    public async Task<ActionResult<List<ComponentRecipeDto>>> GetRecipes()
    {
        var recipes = await _context.ComponentRecipes
            .AsNoTracking()
            .OrderBy(r => r.RecipeCode)
            .ToListAsync();

        return Ok(recipes.Select(ToDto).ToList());
    }

    [HttpPost("recipes")]
    [Authorize(Policy = AuthorizationPolicies.ComponentManagement)]
    public async Task<ActionResult<ComponentRecipeDto>> CreateRecipe([FromBody] ComponentRecipeDto dto)
    {
        // A tenant's recipe belongs to its organisation; only platform administrators create global ones.
        var owner = Heimdall.Shared.Data.TenantWriteScope.OwnerForNewRow(_context, dto.OrganizationId);
        var exists = await _context.ComponentRecipes.IgnoreQueryFilters().AnyAsync(r => r.RecipeCode == dto.RecipeCode && r.OrganizationId == owner);
        if (exists)
        {
            return Conflict(new { error = $"Recipe with code '{dto.RecipeCode}' already exists." });
        }
        if (dto.ExtendsRecipeId is { } parent && !await _context.ComponentRecipes.AnyAsync(r => r.Id == parent))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "The extended recipe does not exist."));
        }

        var recipe = new ComponentRecipe
        {
            Id = Guid.NewGuid(),
            OrganizationId = owner,
            RecipeCode = dto.RecipeCode,
            Name = dto.Name,
            Description = dto.Description,
            Category = dto.Category,
            ExtendsRecipeId = dto.ExtendsRecipeId,
            Manufacturer = dto.Manufacturer,
            ModelNumber = dto.ModelNumber,
            BaseCostEur = dto.BaseCostEur,
            SpecificationSchemaJson = dto.SpecificationSchema?.RootElement.GetRawText(),
            AutoTags = dto.AutoTags ?? new List<string>(),
            EplanCadDefaultsJson = dto.EplanCadDefaults != null ? JsonSerializer.Serialize(dto.EplanCadDefaults) : null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        _context.ComponentRecipes.Add(recipe);
        await _context.SaveChangesAsync();

        dto.Id = recipe.Id;
        dto.OrganizationId = recipe.OrganizationId;
        dto.CreatedAt = recipe.CreatedAt;
        dto.UpdatedAt = recipe.UpdatedAt;

        return CreatedAtAction(nameof(GetRecipeById), new { id = recipe.Id }, dto);
    }

    [HttpGet("recipes/{id}")]
    public async Task<ActionResult<ComponentRecipeDto>> GetRecipeById(Guid id)
    {
        var r = await _context.ComponentRecipes.FirstOrDefaultAsync(x => x.Id == id);
        if (r == null) return NotFound();
        return Ok(ToDto(r));
    }

    /// <summary>The recipe as the API returns it; a stored schema or EPLAN default that no longer parses is returned as null.</summary>
    private static ComponentRecipeDto ToDto(ComponentRecipe r)
    {
        JsonDocument? schema = null;
        if (!string.IsNullOrWhiteSpace(r.SpecificationSchemaJson))
        {
            try { schema = JsonDocument.Parse(r.SpecificationSchemaJson); } catch (JsonException) { /* unreadable stored schema: returned as null */ }
        }

        EplanCadReference? eplanDefaults = null;
        if (!string.IsNullOrWhiteSpace(r.EplanCadDefaultsJson))
        {
            try { eplanDefaults = JsonSerializer.Deserialize<EplanCadReference>(r.EplanCadDefaultsJson); } catch (JsonException) { /* unreadable stored defaults: returned as null */ }
        }

        return new ComponentRecipeDto
        {
            Id = r.Id,
            OrganizationId = r.OrganizationId,
            RecipeCode = r.RecipeCode,
            Name = r.Name,
            Description = r.Description,
            Category = r.Category,
            ExtendsRecipeId = r.ExtendsRecipeId,
            Manufacturer = r.Manufacturer,
            ModelNumber = r.ModelNumber,
            BaseCostEur = r.BaseCostEur,
            SpecificationSchema = schema,
            AutoTags = r.AutoTags,
            EplanCadDefaults = eplanDefaults,
            CreatedAt = r.CreatedAt,
            UpdatedAt = r.UpdatedAt
        };
    }
}
