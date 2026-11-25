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

    [HttpPost("rules")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<TechnicianRule>> CreateRule([FromBody] TechnicianRule rule, CancellationToken cancellationToken)
    {
        // A rule names existing users only: unknown ids are refused, never created as accounts (users are
        // created through user administration).
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        foreach (var (field, id) in new[] { ("technicianId", rule.TechnicianId), ("backupTechnicianId", rule.BackupTechnicianId) })
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (!await db.AuthUsers.AsNoTracking().AnyAsync(u => u.Id == id, cancellationToken))
            {
                return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, $"{field} '{id}' is not a known user."));
            }
        }

        var created = await _repository.CreateRuleAsync(rule, cancellationToken);
        return CreatedAtAction(nameof(GetRuleById), new { id = created.Id }, created);
    }

    [HttpPut("rules/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<TechnicianRule>> UpdateRule(Guid id, [FromBody] TechnicianRule updates, CancellationToken cancellationToken)
    {
        var updated = await _repository.UpdateRuleAsync(id, updates, cancellationToken);
        if (updated == null) return NotFound();
        return Ok(updated);
    }

    [HttpDelete("rules/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<IActionResult> DeleteRule(Guid id, CancellationToken cancellationToken)
    {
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

    [HttpPost("absences")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<ShiftAbsence>> CreateAbsence([FromBody] ShiftAbsence absence, CancellationToken cancellationToken)
    {
        var created = await _repository.CreateAbsenceAsync(absence, cancellationToken);
        return CreatedAtAction(nameof(GetAbsenceById), new { id = created.Id }, created);
    }

    [HttpPut("absences/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<ActionResult<ShiftAbsence>> UpdateAbsence(Guid id, [FromBody] ShiftAbsence updates, CancellationToken cancellationToken)
    {
        var updated = await _repository.UpdateAbsenceAsync(id, updates, cancellationToken);
        if (updated == null) return NotFound();
        return Ok(updated);
    }

    [HttpDelete("absences/{id}")]
    [Authorize(Policy = "MaintenanceOperations")]
    public async Task<IActionResult> DeleteAbsence(Guid id, CancellationToken cancellationToken)
    {
        var success = await _repository.DeleteAbsenceAsync(id, cancellationToken);
        if (!success) return NotFound();
        return NoContent();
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

        // organizationId: only that organisation's members (the people an organisation's personnel group accepts,
        // see DelegationRecipeService.AddPersonnelGroupMemberAsync). The user directory itself stays global.
        var usersQuery = db.AuthUsers.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(organizationId))
        {
            var org = organizationId.Trim();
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
