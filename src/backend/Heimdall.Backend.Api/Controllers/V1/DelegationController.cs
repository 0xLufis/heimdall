namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using Heimdall.Backend.Api.Dtos;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Http;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Configuration;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public class DelegationController : ControllerBase
{
    private readonly IDelegationRecipeService _delegationService;
    private readonly AppDbContext _context;

    public DelegationController(IDelegationRecipeService delegationService, AppDbContext context)
    {
        _delegationService = delegationService;
        _context = context;
    }

    [HttpGet("machine/{machineId}")]
    public async Task<ActionResult<List<DelegationRecipeDto>>> GetRecipesForMachine(string machineId)
    {
        var recipes = await _delegationService.GetRecipesForMachineAsync(machineId);
        return Ok(recipes);
    }

    [NonAction]
    public Task<ActionResult<List<DelegationRecipeDto>>> GetRecipesForMachine(Guid machineId)
        => GetRecipesForMachine(machineId.ToString());

    [HttpPost("bind")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<MachineDelegationBindingDto>> BindRecipe([FromBody] BindRecipeRequest request)
    {
        try
        {
            var result = await _delegationService.BindRecipeToMachineAsync(request.MachineId, request.RecipeId, request.Discipline);
            return Ok(result);
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    [HttpDelete("bindings/{bindingId}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> UnbindRecipe(Guid bindingId)
    {
        var success = await _delegationService.UnbindRecipeFromMachineAsync(bindingId);
        if (!success) return NotFound();
        return NoContent();
    }

    [HttpDelete("recipes/{id}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> DeleteRecipe(Guid id)
    {
        return await _delegationService.DeleteRecipeAsync(id) ? NoContent() : NotFound();
    }

    [HttpDelete("groups/{id}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> DeletePersonnelGroup(Guid id)
    {
        return await _delegationService.DeletePersonnelGroupAsync(id) switch
        {
            PersonnelGroupDeleteResult.Deleted => NoContent(),
            PersonnelGroupDeleteResult.InUse => Conflict(new { error = "Personnel group is still referenced by one or more delegation recipes. Reassign those recipes first." }),
            _ => NotFound()
        };
    }

    [HttpGet("recipes")]
    public async Task<ActionResult<List<DelegationRecipeDto>>> GetAllRecipes()
    {
        var recipes = await _delegationService.GetAllRecipesAsync();
        return Ok(recipes);
    }

    [HttpGet("recipes/{id}")]
    public async Task<ActionResult<DelegationRecipeDto>> GetRecipeById(Guid id)
    {
        var recipe = await _delegationService.GetRecipeByIdAsync(id);
        if (recipe == null) return NotFound();
        return Ok(recipe);
    }

    [HttpPost("recipes")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<DelegationRecipeDto>> CreateOrUpdateRecipe([FromBody] DelegationRecipeDto dto)
    {
        // The people a recipe dedicates go through the dedication checks of every other dedication route (security review
        // r10 A3-8): members of the recipe's organisation whom the caller may dedicate (400 / 403).
        var scope = TenantScopeMiddleware.RequestScope(HttpContext);
        if (await DedicationChecks.CheckAsync(_context, User, "machine-group",
                new[] { ("primaryUserId", dto.PrimaryUserId), ("onCallFallbackUserId", dto.OnCallFallbackUserId) },
                DedicationChecks.MemberOrganization(scope == TenantScopeMiddleware.NoOrganizationSentinel ? null : scope, dto.OrganizationId)) is { } refused)
        {
            return refused;
        }
        try
        {
            var saved = await _delegationService.CreateOrUpdateRecipeAsync(dto);
            return Ok(saved);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    [HttpGet("resolve/{machineId}")]
    public async Task<ActionResult<ResolvedPersonnelDto>> ResolvePersonnel(
        Guid machineId,
        [FromQuery] DelegationDiscipline discipline = DelegationDiscipline.General,
        [FromQuery] WorkerScheduleType scheduleType = WorkerScheduleType.Shift,
        [FromQuery] string? technology = null)
    {
        var resolved = await _delegationService.ResolvePersonnelForMachineAsync(machineId, discipline, scheduleType, technology);
        return Ok(resolved);
    }

    [HttpGet("applicable/{machineId}")]
    public async Task<ActionResult<List<DelegationRecipeDto>>> GetApplicableRecipes(Guid machineId)
    {
        var recipes = await _delegationService.GetRecipesApplicableToMachineAsync(machineId);
        return Ok(recipes);
    }

    [HttpGet("groups")]
    public async Task<ActionResult<List<PersonnelGroupDto>>> GetPersonnelGroups()
    {
        return Ok(await _delegationService.GetPersonnelGroupsAsync());
    }

    /// <summary>One personnel group (tenant-filtered): members, the recipes routing work to it, its machine dedications.</summary>
    [HttpGet("groups/{id:guid}")]
    public async Task<ActionResult<PersonnelGroupDetailDto>> GetPersonnelGroup(Guid id)
    {
        var group = await _delegationService.GetPersonnelGroupDetailAsync(id);
        return group == null ? NotFound() : Ok(group);
    }

    /// <summary>Renames a personnel group or changes its discipline / shift pattern (own organisation's groups only).</summary>
    [HttpPut("groups/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<PersonnelGroupDto>> UpdatePersonnelGroup(Guid id, [FromBody] PersonnelGroupUpdateRequest request)
    {
        try
        {
            var group = await _delegationService.UpdatePersonnelGroupAsync(id, request);
            return group == null ? NotFound() : Ok(group);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    /// <summary>Adds a member; an organisation's group takes only members of that organisation.</summary>
    [HttpPost("groups/{id:guid}/members")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<PersonnelGroupDetailDto>> AddPersonnelGroupMember(Guid id, [FromBody] PersonnelGroupMemberRequest request)
    {
        // A personnel group's members inherit its dedications: adding one is a dedication (security review r10 A3-8).
        if (await DedicationChecks.CheckAsync(_context, User, "machine-group", new[] { ("userId", (string?)request.UserId) }, null, checkUsersExist: false) is { } refused)
        {
            return refused;
        }
        PersonnelGroupMembershipResult result;
        try
        {
            result = await _delegationService.AddPersonnelGroupMemberAsync(id, request);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
        return await MembershipResponse(id, result);
    }

    [HttpDelete("groups/{id:guid}/members/{userId}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<PersonnelGroupDetailDto>> RemovePersonnelGroupMember(Guid id, string userId)
    {
        return await MembershipResponse(id, await _delegationService.RemovePersonnelGroupMemberAsync(id, userId));
    }

    private async Task<ActionResult<PersonnelGroupDetailDto>> MembershipResponse(Guid id, PersonnelGroupMembershipResult result) => result switch
    {
        PersonnelGroupMembershipResult.GroupNotFound => NotFound(),
        PersonnelGroupMembershipResult.UserNotFound => NotFound(new ApiError(ErrorCode.InvalidInput, "The user does not exist.")),
        PersonnelGroupMembershipResult.UserOutsideOrganization => BadRequest(new ApiError(ErrorCode.InvalidInput,
            "The user is not a member of the group's organisation.")),
        _ => Ok(await _delegationService.GetPersonnelGroupDetailAsync(id))
    };

    /// <summary>Machine groups x personnel groups / technicians with direct and inherited dedications (dedications board).</summary>
    [HttpGet("dedications/matrix")]
    public async Task<ActionResult<DedicationMatrixDto>> GetDedicationMatrix()
    {
        return Ok(await _delegationService.GetDedicationMatrixAsync());
    }

    /// <summary>Dedicates a personnel group or technician to a machine group (a delegation recipe; idempotent).</summary>
    [HttpPost("dedications/machine-group")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<DedicationMatrixCellDto>> DedicateToMachineGroup([FromBody] MachineGroupDedicationRequest request)
    {
        // A person dedicated to a machine group: the dedication checks of the machine routes (security review r10 A3-8:
        // the recipe path checked membership only, not the dedication governance).
        if (!string.Equals(request.TargetType, "group", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(request.TargetId))
        {
            var groupOrganization = await _context.MachineGroups.AsNoTracking().Where(g => g.Id == request.MachineGroupId)
                .Select(g => g.OrganizationId).FirstOrDefaultAsync();
            var scope = TenantScopeMiddleware.RequestScope(HttpContext);
            if (await DedicationChecks.CheckAsync(_context, User, "machine-group", new[] { ("targetId", (string?)request.TargetId.Trim()) },
                    DedicationChecks.MemberOrganization(scope == TenantScopeMiddleware.NoOrganizationSentinel ? null : scope, groupOrganization)) is { } refused)
            {
                return refused;
            }
        }
        try
        {
            return Ok(await _delegationService.DedicateToMachineGroupAsync(request));
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    /// <summary>Removes the target's direct recipe dedication from the machine group.</summary>
    [HttpDelete("dedications/machine-group/{machineGroupId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> RemoveMachineGroupDedication(Guid machineGroupId, [FromQuery] string targetType, [FromQuery] string targetId)
    {
        if (string.IsNullOrWhiteSpace(targetId)) return BadRequest(new ApiError(ErrorCode.InvalidInput, "targetId is required."));
        // Removing a person's dedication needs the right to make it (as on the machine routes; security review r10 A3-8).
        if (!string.Equals(targetType, "group", StringComparison.OrdinalIgnoreCase)
            && await DedicationChecks.CheckAsync(_context, User, "machine-group", new[] { ("targetId", (string?)targetId.Trim()) }, null, checkUsersExist: false) is { } refused)
        {
            return refused;
        }
        return await _delegationService.RemoveMachineGroupDedicationAsync(machineGroupId, targetType, targetId) > 0 ? NoContent() : NotFound();
    }

    /// <summary>
    /// Creates a personnel group in the caller's organisation (from the <c>OrgId</c> claim; the
    /// <c>OrganizationId</c> in the body is ignored). A platform administrator without an organisation
    /// creates a global group; any other caller without an organisation is refused. The name is required (400), and
    /// initial members (<c>MemberUserIds</c>) must be existing users and, for an organisation's group, members of that
    /// organisation (400 otherwise), the same rule as adding a member later.
    /// </summary>
    [HttpPost("groups")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<PersonnelGroupDto>> CreatePersonnelGroup(
        [FromBody] PersonnelGroupDto dto,
        [FromServices] IAuthorizationService authorization)
    {
        string? organizationId = User.FindFirst(TenantScopeMiddleware.OrgClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(organizationId))
        {
            bool isPlatformAdmin = (await authorization.AuthorizeAsync(User, AuthorizationPolicies.PlantWideAccess)).Succeeded;
            if (!isPlatformAdmin)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                    "Your account has no organisation; a personnel group cannot be created for it."));
            }
            organizationId = null;
        }

        // SECURITY: the web app's BFF used to refuse a nameless group; the browser now calls this endpoint directly.
        if (string.IsNullOrWhiteSpace(dto.Name))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "A personnel group needs a name."));
        }

        var memberIds = (dto.MemberUserIds ?? new List<string>()).Where(u => !string.IsNullOrWhiteSpace(u)).Select(u => u.Trim()).Distinct().ToList();
        if (memberIds.Count > 0)
        {
            // SECURITY: an organisation's team holds only that organisation's people (as AddPersonnelGroupMember checks).
            var known = await _context.AuthUsers.AsNoTracking().Where(u => memberIds.Contains(u.Id)).Select(u => u.Id).ToListAsync();
            var allowed = organizationId == null
                ? known
                : await _context.AuthMembers.AsNoTracking().Where(m => m.OrganizationId == organizationId && memberIds.Contains(m.UserId)).Select(m => m.UserId).ToListAsync();
            var refused = memberIds.Where(id => !known.Contains(id) || !allowed.Contains(id)).ToList();
            if (refused.Count > 0)
            {
                return BadRequest(new ApiError(ErrorCode.InvalidInput,
                    "Initial members must be existing users of the group's organisation.", string.Join(", ", refused.Take(10))));
            }
        }

        var group = new PersonnelGroup
        {
            // Server-assigned id and tenant: never trust the client to choose either.
            Id = Guid.NewGuid(),
            Name = dto.Name.Trim(),
            Description = dto.Description,
            Discipline = dto.Discipline,
            ShiftPattern = dto.ShiftPattern,
            OrganizationId = organizationId,
            CreatedAt = DateTimeOffset.UtcNow
        };

        foreach (var userId in memberIds)
        {
            group.Members.Add(new PersonnelGroupMember
            {
                Id = Guid.NewGuid(),
                PersonnelGroupId = group.Id,
                UserId = userId,
                JoinedAt = DateTimeOffset.UtcNow
            });
        }

        _context.PersonnelGroups.Add(group);
        await _context.SaveChangesAsync();

        dto.Id = group.Id;
        dto.OrganizationId = group.OrganizationId;
        return CreatedAtAction(nameof(GetPersonnelGroups), new { id = group.Id }, dto);
    }

    [HttpGet("machine/{machineId}/dedications")]
    public async Task<ActionResult<MachineDedicationsDto>> GetMachineDedications(string machineId)
    {
        try
        {
            var dedications = await _delegationService.GetMachineDedicationsAsync(machineId);
            return Ok(dedications);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
    }

    [NonAction]
    public Task<ActionResult<MachineDedicationsDto>> GetMachineDedications(Guid machineId)
        => GetMachineDedications(machineId.ToString());

    /// <summary>The machine a dedication route names (id, custom identifier or name; tenant-filtered), as the service finds it.</summary>
    private Task<Machine?> FindDedicationMachineAsync(string machineIdentifier)
    {
        Guid? id = Guid.TryParse(machineIdentifier, out var parsed) ? parsed : null;
        return _context.Machines.AsNoTracking().FirstOrDefaultAsync(m =>
            (id.HasValue && m.Id == id.Value) || m.CustomIdentifier == machineIdentifier || m.Name == machineIdentifier);
    }

    /// <summary>
    /// The checks of <c>TechnicianController</c>'s dedications for the machine dedication routes (review r9 C-2): the
    /// machine row is the tenant's own (global machines are read-only for tenants, 403), a person exists, is a member of
    /// the organisation and may be dedicated by the caller (<see cref="DedicationChecks"/>, 400 / 403), a group is a
    /// personnel group the caller can see (400). Null when the dedication may go ahead (or the machine is unknown: the
    /// service answers 404).
    /// </summary>
    private async Task<ActionResult?> CheckMachineDedicationAsync(string machineIdentifier, string targetType, string? targetId)
    {
        var machine = await FindDedicationMachineAsync(machineIdentifier);
        if (machine == null) return null;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);
        if (string.Equals(targetType, "group", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.TryParse(targetId, out var groupId) && await _context.PersonnelGroups.AsNoTracking().AnyAsync(g => g.Id == groupId)
                ? null
                : BadRequest(new ApiError(ErrorCode.InvalidInput, $"targetId '{targetId}' is not a personnel group."));
        }
        if (string.IsNullOrWhiteSpace(targetId)) return null; // the service answers 400
        return await DedicationChecks.CheckAsync(_context, User, "machine", new[] { ("targetId", (string?)targetId) },
            DedicationChecks.MemberOrganization(TenantScopeMiddleware.RequestScope(HttpContext), machine.OrganizationId));
    }

    /// <summary>
    /// Removing machine dedications: the machine row is the tenant's own, and the caller could have made every person
    /// dedication it removes (<see cref="DedicationGovernance"/>; 403 otherwise).
    /// </summary>
    private async Task<ActionResult?> CheckMachineDedicationRemovalAsync(string machineIdentifier, string? targetId, string? technology)
    {
        var machine = await FindDedicationMachineAsync(machineIdentifier);
        if (machine == null) return null;
        TenantWriteScope.EnsureMayChange(_context, machine.OrganizationId);
        var target = machine.Id.ToString();
        var people = await _context.TechnicianRules.AsNoTracking()
            .Where(r => r.ScopeType == "machine" && r.TargetId == target && (r.AssignedByRole == null || r.AssignedByRole != "group"))
            .Where(r => string.IsNullOrWhiteSpace(targetId) || r.TechnicianId == targetId)
            .Where(r => string.IsNullOrWhiteSpace(technology) || r.CategoryFilter == technology || (technology == "General" && string.IsNullOrEmpty(r.CategoryFilter)))
            .Select(r => r.TechnicianId)
            .ToListAsync();
        foreach (var person in people.Distinct())
        {
            var refusal = await DedicationChecks.CheckAsync(_context, User, "machine", new[] { ("technicianId", (string?)person) }, null, checkUsersExist: false);
            if (refusal != null) return refusal;
        }
        return null;
    }

    [HttpPost("machine/{machineId}/dedicate")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult<MachineDedicationsDto>> DedicateToMachine(string machineId, [FromBody] DedicationAssignmentRequest request)
    {
        if (await CheckMachineDedicationAsync(machineId, request.TargetType, request.TargetId) is { } refused) return refused;
        try
        {
            var result = await _delegationService.DedicateToMachineAsync(machineId, request);
            return Ok(result);
        }
        catch (KeyNotFoundException)
        {
            return NotFound();
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    [NonAction]
    public Task<ActionResult<MachineDedicationsDto>> DedicateToMachine(Guid machineId, DedicationAssignmentRequest request)
        => DedicateToMachine(machineId.ToString(), request);

    [HttpDelete("machine/{machineId}/dedicate")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> RemoveMachineDedication(
        string machineId,
        [FromQuery] string? targetId = null,
        [FromQuery] string? technology = null)
    {
        if (await CheckMachineDedicationRemovalAsync(machineId, targetId, technology) is { } refused) return refused;
        var success = await _delegationService.RemoveMachineDedicationAsync(machineId, targetId, technology);
        if (!success) return NotFound();
        return NoContent();
    }

    [NonAction]
    public Task<ActionResult> RemoveMachineDedication(Guid machineId, string? targetId = null, string? technology = null)
        => RemoveMachineDedication(machineId.ToString(), targetId, technology);

    [HttpGet("user/{userId}/dedications")]
    public async Task<ActionResult<UserDedicationsDto>> GetUserDedications(string userId)
    {
        var dedications = await _delegationService.GetUserDedicationsAsync(userId);
        return Ok(dedications);
    }

    [HttpPost("user/{userId}/dedicate-machine/{machineId}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> DedicateUserToMachine(
        string userId,
        string machineId,
        [FromQuery] string? technology = null)
    {
        if (await CheckMachineDedicationAsync(machineId, "person", userId) is { } refused) return refused;
        var success = await _delegationService.DedicateUserToMachineAsync(userId, machineId, technology);
        if (!success) return NotFound();
        return Ok(new { success = true });
    }

    [NonAction]
    public Task<ActionResult> DedicateUserToMachine(string userId, Guid machineId, string? technology = null)
        => DedicateUserToMachine(userId, machineId.ToString(), technology);

    [HttpDelete("user/{userId}/dedicate-machine/{machineId}")]
    [Authorize(Policy = AuthorizationPolicies.DelegationManagement)]
    public async Task<ActionResult> RemoveUserDedicationFromMachine(
        string userId,
        string machineId,
        [FromQuery] string? technology = null)
    {
        if (await CheckMachineDedicationRemovalAsync(machineId, userId, technology) is { } refused) return refused;
        var success = await _delegationService.RemoveUserDedicationFromMachineAsync(userId, machineId, technology);
        if (!success) return NotFound();
        return NoContent();
    }

    [NonAction]
    public Task<ActionResult> RemoveUserDedicationFromMachine(string userId, Guid machineId, string? technology = null)
        => RemoveUserDedicationFromMachine(userId, machineId.ToString(), technology);
}
