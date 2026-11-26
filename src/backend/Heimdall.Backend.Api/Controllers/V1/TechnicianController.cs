namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using Heimdall.Backend.Api.Dtos;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public class TechnicianController : ControllerBase
{
    private readonly ITechnicianRepository _repository;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;

    public TechnicianController(ITechnicianRepository repository, IDbContextFactory<AppDbContext> dbContextFactory)
    {
        _repository = repository;
        _dbContextFactory = dbContextFactory;
    }

    // --- Rules Endpoints ---

    [HttpGet("rules")]
    public async Task<ActionResult<List<TechnicianRule>>> GetRules(CancellationToken cancellationToken)
    {
        var rules = await _repository.GetRulesAsync(cancellationToken);
        return Ok(rules);
    }

    [HttpGet("rules/{id}")]
    public async Task<ActionResult<TechnicianRule>> GetRuleById(Guid id, CancellationToken cancellationToken)
    {
        var rule = await _repository.GetRuleByIdAsync(id, cancellationToken);
        if (rule == null) return NotFound();
        return Ok(rule);
    }

    /// <summary>
    /// Creates a dedication. The body is a <see cref="TechnicianRuleWriteDto"/>: id, organisation, creation time
    /// and <c>assignedByRole</c> are set by the server. <c>technicianId</c> / <c>backupTechnicianId</c> must
    /// name existing users (400), and the caller must be allowed to dedicate them to this scope
    /// (<see cref="DedicationGovernance"/>; 403 otherwise).
    /// </summary>
    [HttpPost("rules")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<TechnicianRule>> CreateRule([FromBody] TechnicianRuleWriteDto rule, CancellationToken cancellationToken)
    {
        var refusal = await CheckDedicationAsync(rule, cancellationToken);
        if (refusal != null) return refusal;

        // AssignedByRole stays null: the delegation recipes use it for their "group" / "person" dedications.
        var created = await _repository.CreateRuleAsync(ToEntity(rule), cancellationToken);
        return CreatedAtAction(nameof(GetRuleById), new { id = created.Id }, created);
    }

    /// <summary>
    /// Changes a dedication: the same body and checks as <see cref="CreateRule"/>; the stored
    /// <c>assignedByRole</c> is kept.
    /// </summary>
    [HttpPut("rules/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<TechnicianRule>> UpdateRule(Guid id, [FromBody] TechnicianRuleWriteDto updates, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetRuleByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        // A technician may not take over somebody else's dedication by rewriting it to itself.
        var current = await CheckStoredRuleAsync(existing, cancellationToken);
        if (current != null) return current;
        var refusal = await CheckDedicationAsync(updates, cancellationToken);
        if (refusal != null) return refusal;

        var entity = ToEntity(updates);
        entity.AssignedByRole = existing.AssignedByRole;
        var updated = await _repository.UpdateRuleAsync(id, entity, cancellationToken);
        if (updated == null) return NotFound();
        return Ok(updated);
    }

    /// <summary>
    /// Null when the caller could have made <paramref name="existing"/> (<see cref="DedicationGovernance"/>), so
    /// it may change or delete it; else the 403. A dedicated user that no longer exists does not block this.
    /// </summary>
    private Task<ActionResult?> CheckStoredRuleAsync(TechnicianRule existing, CancellationToken cancellationToken) =>
        CheckDedicationAsync(new TechnicianRuleWriteDto
        {
            TechnicianId = existing.TechnicianId,
            BackupTechnicianId = existing.BackupTechnicianId,
            ScopeType = existing.ScopeType
        }, cancellationToken, checkUsersExist: false);

    /// <summary>The entity for <paramref name="rule"/>; id, organisation and creation time are set by the repository.</summary>
    private static TechnicianRule ToEntity(TechnicianRuleWriteDto rule) => new()
    {
        Name = rule.Name,
        TechnicianId = rule.TechnicianId,
        TechnicianName = rule.TechnicianName,
        TechnicianEmail = rule.TechnicianEmail,
        ScopeType = rule.ScopeType,
        TargetId = rule.TargetId,
        CategoryFilter = rule.CategoryFilter,
        BackupTechnicianId = string.IsNullOrWhiteSpace(rule.BackupTechnicianId) ? null : rule.BackupTechnicianId,
        BackupTechnicianName = rule.BackupTechnicianName
    };

    /// <summary>
    /// Null when the caller may dedicate <paramref name="rule"/>'s technician and backup to its scope; else the
    /// answer (<see cref="DedicationChecks"/>): 400 for a user id that does not exist (never created as an account:
    /// users come from user administration) or that is not a member of the caller's organisation (review r9 C-3), 403
    /// for a governance violation. A new rule's target must be something the caller can see: a station for a machine
    /// scope (id, custom identifier or name), a machine group for a group id (400 otherwise).
    /// </summary>
    private async Task<ActionResult?> CheckDedicationAsync(TechnicianRuleWriteDto rule, CancellationToken cancellationToken, bool checkUsersExist = true)
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext, cancellationToken);
        var refusal = await DedicationChecks.CheckAsync(db, User, rule.ScopeType,
            new[] { ("technicianId", (string?)rule.TechnicianId), ("backupTechnicianId", rule.BackupTechnicianId) },
            TenantScopeMiddleware.RequestScope(HttpContext), checkUsersExist, cancellationToken);
        if (refusal != null || !checkUsersExist) return refusal;
        return await TargetVisibleAsync(db, rule.ScopeType, rule.TargetId, cancellationToken)
            ? null
            : BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, $"targetId '{rule.TargetId}' is not a station or machine group you can see."));
    }

    /// <summary>
    /// Whether a rule's target exists for the caller (tenant-filtered context): a machine scope names a station by id,
    /// custom identifier or name; a group scope with a GUID names a machine group (a typed line name stays free text);
    /// a technology scope names a machine type (free text).
    /// </summary>
    private static async Task<bool> TargetVisibleAsync(AppDbContext db, string? scopeType, string? targetId, CancellationToken cancellationToken)
    {
        var target = targetId?.Trim();
        if (string.IsNullOrEmpty(target)) return true;
        var scope = (scopeType ?? string.Empty).ToLowerInvariant();
        if (scope.Contains("machine"))
        {
            Guid? id = Guid.TryParse(target, out var parsed) ? parsed : null;
            return await db.Machines.AsNoTracking().AnyAsync(m => (id.HasValue && m.Id == id.Value) || m.CustomIdentifier == target || m.Name == target, cancellationToken);
        }
        if ((scope.Contains("group") || scope.Contains("line")) && Guid.TryParse(target, out var groupId))
        {
            return await db.MachineGroups.AsNoTracking().AnyAsync(g => g.Id == groupId, cancellationToken);
        }
        return true;
    }

    /// <summary>Deletes a dedication the caller could have made (<see cref="DedicationGovernance"/>; 403 otherwise).</summary>
    [HttpDelete("rules/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<IActionResult> DeleteRule(Guid id, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetRuleByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        var refusal = await CheckStoredRuleAsync(existing, cancellationToken);
        if (refusal != null) return refusal;
        var success = await _repository.DeleteRuleAsync(id, cancellationToken);
        if (!success) return NotFound();
        return NoContent();
    }

    // --- Absences Endpoints ---

    [HttpGet("absences")]
    public async Task<ActionResult<List<ShiftAbsence>>> GetAbsences(CancellationToken cancellationToken)
    {
        var absences = await _repository.GetAbsencesAsync(cancellationToken);
        return Ok(absences);
    }

    [HttpGet("absences/{id}")]
    public async Task<ActionResult<ShiftAbsence>> GetAbsenceById(Guid id, CancellationToken cancellationToken)
    {
        var absence = await _repository.GetAbsenceByIdAsync(id, cancellationToken);
        if (absence == null) return NotFound();
        return Ok(absence);
    }

    /// <summary>
    /// Records an absence (<see cref="ShiftAbsenceWriteDto"/>): the absent person and the backup are users of the
    /// caller's organisation, the caller may manage the absent person (<see cref="DedicationChecks"/>; 400 / 403), and
    /// <c>markedBy</c> is the caller.
    /// </summary>
    [HttpPost("absences")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<ShiftAbsence>> CreateAbsence([FromBody] ShiftAbsenceWriteDto absence, CancellationToken cancellationToken)
    {
        var (entity, refusal) = await CheckAbsenceAsync(absence, cancellationToken);
        if (refusal != null) return refusal;
        var created = await _repository.CreateAbsenceAsync(entity!, cancellationToken);
        return CreatedAtAction(nameof(GetAbsenceById), new { id = created.Id }, created);
    }

    /// <summary>Changes an absence the caller may manage (stored and new absent person), with the checks of <see cref="CreateAbsence"/>.</summary>
    [HttpPut("absences/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<ShiftAbsence>> UpdateAbsence(Guid id, [FromBody] ShiftAbsenceWriteDto updates, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetAbsenceByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        if (await CheckStoredAbsenceAsync(existing, cancellationToken) is { } current) return current;
        var (entity, refusal) = await CheckAbsenceAsync(updates, cancellationToken);
        if (refusal != null) return refusal;
        var updated = await _repository.UpdateAbsenceAsync(id, entity!, cancellationToken);
        if (updated == null) return NotFound();
        return Ok(updated);
    }

    /// <summary>Deletes an absence the caller may manage (403 otherwise: nobody removes a colleague's absence they could not have recorded).</summary>
    [HttpDelete("absences/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<IActionResult> DeleteAbsence(Guid id, CancellationToken cancellationToken)
    {
        var existing = await _repository.GetAbsenceByIdAsync(id, cancellationToken);
        if (existing == null) return NotFound();
        if (await CheckStoredAbsenceAsync(existing, cancellationToken) is { } current) return current;
        var success = await _repository.DeleteAbsenceAsync(id, cancellationToken);
        if (!success) return NotFound();
        return NoContent();
    }

    /// <summary>The entity for an absence body, or the refusal (unknown or foreign user 400, governance 403).</summary>
    private async Task<(ShiftAbsence? Entity, ActionResult? Refusal)> CheckAbsenceAsync(ShiftAbsenceWriteDto absence, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext, cancellationToken);
        var organization = TenantScopeMiddleware.RequestScope(HttpContext);
        // The backup is not marked absent: only its existence and membership are checked (the absent person is governed).
        ActionResult? refusal = await DedicationChecks.CheckAsync(db, User, "absence", new[] { ("technicianId", (string?)absence.TechnicianId) }, organization, cancellationToken: cancellationToken);
        if (refusal == null && !string.IsNullOrWhiteSpace(absence.BackupTechnicianId))
        {
            refusal = await BackupRefusalAsync(db, absence.BackupTechnicianId, organization, cancellationToken);
        }
        if (refusal != null) return (null, refusal);
        if (absence.EndDate == default) return (null, BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "endDate is required.")));
        var name = string.IsNullOrWhiteSpace(absence.TechnicianName)
            ? await db.AuthUsers.AsNoTracking().Where(u => u.Id == absence.TechnicianId).Select(u => u.Name).FirstOrDefaultAsync(cancellationToken)
            : absence.TechnicianName.Trim();
        return (new ShiftAbsence
        {
            TechnicianId = absence.TechnicianId,
            TechnicianName = name ?? absence.TechnicianId,
            Reason = absence.Reason,
            // Npgsql writes only UTC offsets to timestamptz: a body with "+01:00" used to fail the save with a 500.
            StartDate = (absence.StartDate ?? DateTimeOffset.UtcNow).ToUniversalTime(),
            EndDate = absence.EndDate.ToUniversalTime(),
            BackupTechnicianId = string.IsNullOrWhiteSpace(absence.BackupTechnicianId) ? null : absence.BackupTechnicianId,
            BackupTechnicianName = absence.BackupTechnicianName,
            Active = absence.Active,
            MarkedBy = User.DisplayNameOrId() ?? "unknown"
        }, null);
    }

    /// <summary>400 when the backup is not a user of the organisation; null otherwise.</summary>
    private async Task<ActionResult?> BackupRefusalAsync(AppDbContext db, string backupId, string? organization, CancellationToken cancellationToken)
    {
        var exists = await db.AuthUsers.AsNoTracking().AnyAsync(u => u.Id == backupId, cancellationToken);
        var member = organization == null || await db.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == backupId && m.OrganizationId == organization, cancellationToken);
        return exists && member ? null : BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
            $"backupTechnicianId '{backupId}' is not a user of the organisation."));
    }

    /// <summary>403 unless the caller could have recorded the stored absence (its absent person may since have left).</summary>
    private async Task<ActionResult?> CheckStoredAbsenceAsync(ShiftAbsence existing, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext, cancellationToken);
        return await DedicationChecks.CheckAsync(db, User, "absence", new[] { ("technicianId", (string?)existing.TechnicianId) }, null, checkUsersExist: false, cancellationToken);
    }

    // --- Candidates Endpoint ---

    [HttpGet("candidates")]
    public async Task<ActionResult<List<TechnicianCandidateDto>>> GetCandidates(
        [FromQuery] string? role,
        [FromQuery] string? search,
        CancellationToken cancellationToken,
        [FromQuery] string? organizationId = null)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);

        // The people the caller may dedicate (review r9 C-5): a tenant gets its own organisation's members whatever
        // organizationId says (a user without an organisation: nobody); a platform administrator everybody, or the
        // members of organizationId (the people an organisation's personnel group accepts, see
        // DelegationRecipeService.AddPersonnelGroupMemberAsync).
        var scope = TenantScopeMiddleware.RequestScope(HttpContext);
        var org = scope ?? (string.IsNullOrWhiteSpace(organizationId) ? null : organizationId.Trim());
        var usersQuery = db.AuthUsers.AsNoTracking();
        if (org != null)
        {
            usersQuery = usersQuery.Where(u => db.AuthMembers.Any(m => m.UserId == u.Id && m.OrganizationId == org));
        }
        var users = await usersQuery.ToListAsync(cancellationToken);

        var rules = await _repository.GetRulesAsync(cancellationToken);
        var absences = await _repository.GetAbsencesAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        var candidates = users.Select(u =>
        {
            var isOoo = absences.Any(a => a.Active && a.TechnicianId == u.Id && a.StartDate <= now && a.EndDate >= now);
            var assignedCount = rules.Count(r => r.TechnicianId == u.Id);

            return new TechnicianCandidateDto
            {
                Id = u.Id,
                Name = u.Name,
                Email = u.Email,
                Role = u.Role ?? HeimdallRoles.Technician,
                IsOutOfOffice = isOoo,
                AssignedRulesCount = assignedCount
            };
        }).ToList();

        if (!string.IsNullOrWhiteSpace(role))
        {
            var r = role.Trim().ToLowerInvariant();
            if (r == "technician")
            {
                candidates = candidates.Where(c => c.Role.Equals(HeimdallRoles.Technician, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            else if (r == "engineer_technician")
            {
                candidates = candidates.Where(c =>
                    c.Role.Equals(HeimdallRoles.Technician, StringComparison.OrdinalIgnoreCase) ||
                    c.Role.Equals(HeimdallRoles.Engineer, StringComparison.OrdinalIgnoreCase) ||
                    c.Role.Equals(HeimdallRoles.ControlsEngineer, StringComparison.OrdinalIgnoreCase) ||
                    c.Role.Equals(HeimdallRoles.LeadEngineer, StringComparison.OrdinalIgnoreCase) ||
                    c.Role.Equals(HeimdallRoles.GroupLeader, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            else
            {
                candidates = candidates.Where(c => c.Role.Equals(r, StringComparison.OrdinalIgnoreCase)).ToList();
            }
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim();
            candidates = candidates.Where(c =>
                c.Name.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                c.Email.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                (c.Department?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (c.Specialization?.Contains(s, StringComparison.OrdinalIgnoreCase) ?? false)).ToList();
        }

        return Ok(candidates);
    }
}
