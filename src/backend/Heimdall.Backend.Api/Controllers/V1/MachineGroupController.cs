namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Machine groups (business units, projects, lines, sub-lines, technology fleets, manual groups).
///
/// Reads are global: every signed-in user sees every group. Writes (create, update incl. machine
/// membership, delete) additionally to <see cref="AuthorizationPolicies.EndpointConfigManagement"/>
/// are scoped by the group's <see cref="MachineGroup.OrganizationId"/>:
/// <list type="bullet">
///   <item>platform administrators and the plant director (<see cref="AuthorizationPolicies.PlantWideAccess"/>): any group;</item>
///   <item>an organization's groups: members of that organization;</item>
///   <item>groups without an organization (platform-managed fleets that span organizations):
///   platform administrators and <see cref="AuthorizationPolicies.EngineeringAdministration"/>, whose
///   remit is exactly the plant-wide machine-group structure.</item>
/// </list>
/// New groups belong to the caller's active organization; only platform administrators may pick
/// another one (or none, by posting an empty <c>organizationId</c>) or move a group between organizations.
/// Members are machines visible to the caller; they are kept in both member stores
/// (<c>machine_ids_json</c> and <c>machine_group_memberships</c>) and returned as <c>machineIds</c>.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class MachineGroupController : ControllerBase
{
    private readonly IMachineGroupRepository _repository;
    private readonly IAuthorizationService? _authorization;

    public MachineGroupController(IMachineGroupRepository repository, IAuthorizationService? authorization = null)
    {
        _repository = repository;
        _authorization = authorization;
    }

    [HttpGet]
    public async Task<ActionResult<List<MachineGroupDto>>> GetAll(CancellationToken cancellationToken)
    {
        var groups = await _repository.GetAllAsync(cancellationToken);
        return Ok(groups.Select(MachineGroupDto.From).ToList());
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<MachineGroupDto>> GetById(Guid id, CancellationToken cancellationToken)
    {
        var group = await _repository.GetByIdAsync(id, cancellationToken);
        if (group == null) return NotFound();
        return Ok(MachineGroupDto.From(group));
    }

    /// <summary>Creates a group with its type and explicit members (machines visible to the caller only).</summary>
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<MachineGroupDto>> Create([FromBody] MachineGroupWriteDto dto, CancellationToken cancellationToken)
    {
        var group = dto.ToEntity();
        if (string.IsNullOrWhiteSpace(group.Name)) return BadRequest(new { message = "name is required." });

        var isPlatformAdmin = await SatisfiesAsync(AuthorizationPolicies.PlantWideAccess);
        string? organizationId;
        if (isPlatformAdmin && dto.OrganizationId != null)
        {
            // A platform administrator picks the organization; an empty value means platform-managed.
            organizationId = string.IsNullOrWhiteSpace(dto.OrganizationId) ? null : dto.OrganizationId.Trim();
            if (organizationId != null && !await _repository.OrganizationExistsAsync(organizationId, cancellationToken))
            {
                return BadRequest(new { message = $"Organization '{organizationId}' does not exist." });
            }
        }
        else
        {
            organizationId = await ActiveOrganizationIdAsync(cancellationToken);
        }

        if (!await CanWriteAsync(organizationId, cancellationToken))
        {
            return Forbidden(organizationId == null
                ? "Machine groups without an organization are platform-managed: only platform and engineering administrators may create them. Switch to an organization you are a member of first."
                : $"Only members of organization '{organizationId}' may create machine groups for it.");
        }

        var (members, memberError) = await ValidateMembersAsync(dto, cancellationToken);
        if (memberError != null) return memberError;
        if (await ParentErrorAsync(group.ParentId, organizationId, cancellationToken) is { } parentError) return parentError;

        group.OrganizationId = organizationId;
        var created = await _repository.CreateAsync(group, cancellationToken);
        if (members is { Count: > 0 })
        {
            await _repository.SetMembersAsync(created.Id, members, CallerId, cancellationToken);
        }
        var stored = await _repository.GetByIdAsync(created.Id, cancellationToken) ?? created;
        return CreatedAtAction(nameof(GetById), new { id = created.Id }, MachineGroupDto.From(stored));
    }

    /// <summary>
    /// Replaces the group's fields, including its type. Members are replaced when the body names
    /// them (<c>machineIds</c> / <c>machineIdsJson</c>) and kept otherwise.
    /// </summary>
    [HttpPut("{id}")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<MachineGroupDto>> Update(Guid id, [FromBody] MachineGroupWriteDto dto, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        if (!await CanWriteAsync(existing.OrganizationId, cancellationToken)) return ForbiddenFor(existing);

        var updates = dto.ToEntity();
        if (string.IsNullOrWhiteSpace(updates.Name)) return BadRequest(new { message = "name is required." });
        if (await SatisfiesAsync(AuthorizationPolicies.PlantWideAccess))
        {
            // PUT replaces every field: the posted organization (null / empty = platform-managed) applies.
            var target = string.IsNullOrWhiteSpace(dto.OrganizationId) ? null : dto.OrganizationId.Trim();
            if (target != null && target != existing.OrganizationId && !await _repository.OrganizationExistsAsync(target, cancellationToken))
            {
                return BadRequest(new { message = $"Organization '{target}' does not exist." });
            }
            updates.OrganizationId = target;
        }
        else
        {
            // Everyone else edits the group where it is; moving it to another organization is refused silently.
            updates.OrganizationId = existing.OrganizationId;
        }

        var (members, memberError) = await ValidateMembersAsync(dto, cancellationToken, existing.GetMachineIds());
        if (memberError != null) return memberError;
        if (updates.ParentId != existing.ParentId && await ParentErrorAsync(updates.ParentId, updates.OrganizationId, cancellationToken) is { } parentError)
            return parentError;
        // The entity column is written by SetMembersAsync; UpdateAsync keeps it as it is.
        updates.MachineIdsJson = existing.MachineIdsJson;

        try
        {
            if (await _repository.UpdateAsync(id, updates, cancellationToken) == null) return NotFound();
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { message = ex.Message });
        }
        if (members != null)
        {
            await _repository.SetMembersAsync(id, members, CallerId, cancellationToken);
        }
        var stored = await _repository.GetByIdAsync(id, cancellationToken);
        return stored == null ? NotFound() : Ok(MachineGroupDto.From(stored));
    }

    /// <summary>Adds explicit members (same write scope as an update).</summary>
    [HttpPost("{id}/members")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<MachineGroupDto>> AddMembers(Guid id, [FromBody] MachineGroupMembersDto dto, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        if (!await CanWriteAsync(existing.OrganizationId, cancellationToken)) return ForbiddenFor(existing);
        var (members, memberError) = await ValidateMembersAsync(new MachineGroupWriteDto { MachineIds = dto.MachineIds }, cancellationToken, existing.GetMachineIds());
        if (memberError != null) return memberError;

        await _repository.AddMembersAsync(id, members!, CallerId, cancellationToken);
        var stored = await _repository.GetByIdAsync(id, cancellationToken);
        return stored == null ? NotFound() : Ok(MachineGroupDto.From(stored));
    }

    /// <summary>Removes an explicit member; 404 when the machine was none.</summary>
    [HttpDelete("{id}/members/{machineId}")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> RemoveMember(Guid id, Guid machineId, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        if (!await CanWriteAsync(existing.OrganizationId, cancellationToken)) return ForbiddenFor(existing);
        return await _repository.RemoveMemberAsync(id, machineId, cancellationToken) ? NoContent() : NotFound();
    }

    [HttpDelete("{id}")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        if (!await CanWriteAsync(existing.OrganizationId, cancellationToken)) return ForbiddenFor(existing);

        var success = await _repository.DeleteAsync(id, cancellationToken);
        if (!success) return NotFound();
        return NoContent();
    }

    private string? CallerId => User?.FindFirstValue(ClaimTypes.NameIdentifier);

    /// <summary>
    /// The member list the body asks for (null: none named), or a 400 when it is malformed or names
    /// machines the caller cannot see (unknown, or another organization's).
    /// </summary>
    private async Task<(List<Guid>? Members, ActionResult? Error)> ValidateMembersAsync(
        MachineGroupWriteDto dto, CancellationToken cancellationToken, IReadOnlyCollection<Guid>? currentMembers = null)
    {
        List<Guid>? members;
        try
        {
            members = dto.RequestedMembers();
        }
        catch (System.Text.Json.JsonException)
        {
            return (null, BadRequest(new { message = "machineIdsJson must be a JSON array of machine ids." }));
        }
        if (members == null) return (null, null);
        members = members.Distinct().ToList();
        // Only machines being added are checked: a member that was deleted since, or that a platform
        // administrator added from another organization, must not block every later edit.
        var added = currentMembers == null ? members : members.Where(m => !currentMembers.Contains(m)).ToList();
        var unknown = await _repository.FindUnknownMachineIdsAsync(added, cancellationToken);
        return unknown.Count > 0
            ? (null, BadRequest(new { message = "Unknown machines: " + string.Join(", ", unknown), unknownMachineIds = unknown }))
            : (members, null);
    }

    /// <summary>
    /// A parent must exist and be a global group or one of the group's own organisation (security review r9 B-7: a parent of
    /// another organisation put the group into that organisation's tree); 400 otherwise, null when it is fine.
    /// </summary>
    private async Task<ActionResult?> ParentErrorAsync(Guid? parentId, string? organizationId, CancellationToken cancellationToken)
    {
        if (parentId is not { } id) return null;
        var parent = await _repository.GetByIdAsync(id, cancellationToken);
        if (parent == null) return BadRequest(new { message = $"Parent group '{id}' was not found." });
        if (parent.OrganizationId != null && parent.OrganizationId != organizationId)
            return BadRequest(new { message = "The parent group belongs to another organization; a group's parent is a global group or one of its own organization." });
        return null;
    }

    /// <summary>The write rule described on the class. Fails closed without an authorization service.</summary>
    private async Task<bool> CanWriteAsync(string? organizationId, CancellationToken cancellationToken)
    {
        if (await SatisfiesAsync(AuthorizationPolicies.PlantWideAccess)) return true;
        if (organizationId == null) return await SatisfiesAsync(AuthorizationPolicies.EngineeringAdministration);

        var userId = User?.FindFirstValue(ClaimTypes.NameIdentifier);
        return !string.IsNullOrEmpty(userId)
               && await _repository.IsOrganizationMemberAsync(userId, organizationId, cancellationToken);
    }

    /// <summary>
    /// The session's active organization (the <c>OrgId</c> claim, which BetterAuthHandler only issues
    /// while the user is a member). Synthetic organizations of the development fallback principals
    /// ("Heimdall Root", "Global") are not real organizations and count as none.
    /// </summary>
    private async Task<string?> ActiveOrganizationIdAsync(CancellationToken cancellationToken)
    {
        var orgId = User?.FindFirstValue(TenantScopeMiddleware.OrgClaimType);
        if (string.IsNullOrWhiteSpace(orgId)) return null;
        return await _repository.OrganizationExistsAsync(orgId, cancellationToken) ? orgId : null;
    }

    private async Task<bool> SatisfiesAsync(string policy) =>
        _authorization != null && User != null && (await _authorization.AuthorizeAsync(User, policy)).Succeeded;

    private ObjectResult ForbiddenFor(MachineGroup group) => Forbidden(group.OrganizationId == null
        ? $"Machine group '{group.Name}' is platform-managed: only platform and engineering administrators may change it."
        : $"Machine group '{group.Name}' belongs to organization '{group.OrganizationId}': only its members may change it.");

    private ObjectResult Forbidden(string message) =>
        StatusCode(StatusCodes.Status403Forbidden, new { message });
}
