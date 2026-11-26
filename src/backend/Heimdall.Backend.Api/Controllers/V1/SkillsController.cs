namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using Heimdall.Backend.Api.Dtos;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Skills catalogue and personnel certifications. Organization-scoped: the request context's query filters show a
/// tenant its own entries plus shared ones (no organization); writes need <see cref="AuthorizationPolicies.SkillsManagement"/>
/// and touch only the caller's organization, shared entries only platform administrators.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class SkillsController : ControllerBase
{
    private readonly AppDbContext _context;

    public SkillsController(AppDbContext context)
    {
        _context = context;
    }

    /// <summary>Null for platform administrators (unscoped), otherwise the organization or the no-organization sentinel.</summary>
    private string? Scope => TenantScopeMiddleware.RequestScope(HttpContext);

    /// <summary>True when the caller may change an entry of <paramref name="organizationId"/>.</summary>
    private bool MayWrite(string? organizationId) => Scope == null || (organizationId != null && organizationId == Scope);

    private ObjectResult NoOrganization() => StatusCode(StatusCodes.Status403Forbidden,
        new ApiError(ErrorCode.AccessDenied, "Select an active organization to manage its skills."));

    private ObjectResult SharedEntry() => StatusCode(StatusCodes.Status403Forbidden,
        new ApiError(ErrorCode.AccessDenied, "Shared catalogue entries can only be changed by platform administrators."));

    private static SkillDefinitionDto ToDto(SkillDefinition s) => new()
    {
        Id = s.Id,
        Code = s.Code,
        Name = s.Name,
        Description = s.Description,
        Category = s.Category,
        Issuer = s.Issuer,
        ValidityMonths = s.ValidityMonths,
        CreatedAt = s.CreatedAt,
        OrganizationId = s.OrganizationId
    };

    [HttpGet("catalog")]
    public async Task<ActionResult<List<SkillDefinitionDto>>> GetSkillCatalog()
    {
        var skills = await _context.SkillDefinitions
            .AsNoTracking()
            .OrderBy(s => s.Category)
            .ThenBy(s => s.Name)
            .ToListAsync();
        return Ok(skills.Select(ToDto).ToList());
    }

    /// <summary>Creates a catalogue entry in the caller's organization (platform administrators: <c>organizationId</c> or shared).</summary>
    [HttpPost("catalog")]
    [Authorize(Policy = AuthorizationPolicies.SkillsManagement)]
    public async Task<ActionResult<SkillDefinitionDto>> CreateSkillDefinition([FromBody] SkillDefinitionDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Code) || string.IsNullOrWhiteSpace(dto.Name))
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "code and name are required."));
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();

        var organizationId = Scope ?? (string.IsNullOrWhiteSpace(dto.OrganizationId) ? null : dto.OrganizationId.Trim());
        var code = dto.Code.Trim().ToUpperInvariant();
        if (await _context.SkillDefinitions.IgnoreQueryFilters().AnyAsync(s => s.OrganizationId == organizationId && s.Code == code))
            return Conflict(new ApiError(ErrorCode.InvalidInput, $"Skill code '{code}' already exists."));

        var skill = new SkillDefinition
        {
            // Server-assigned (review r9 C-8): a client id that exists elsewhere was a 500, and ids are never chosen by clients.
            Id = Guid.NewGuid(),
            Code = code,
            Name = dto.Name.Trim(),
            Description = dto.Description,
            Category = dto.Category,
            Issuer = dto.Issuer,
            ValidityMonths = dto.ValidityMonths,
            OrganizationId = organizationId,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _context.SkillDefinitions.Add(skill);
        await _context.SaveChangesAsync();
        return CreatedAtAction(nameof(GetSkillCatalog), new { id = skill.Id }, ToDto(skill));
    }

    /// <summary>Changes name, description, category, issuer and validity (the code and organization stay).</summary>
    [HttpPut("catalog/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.SkillsManagement)]
    public async Task<ActionResult<SkillDefinitionDto>> UpdateSkillDefinition(Guid id, [FromBody] SkillDefinitionDto dto)
    {
        var skill = await _context.SkillDefinitions.FirstOrDefaultAsync(s => s.Id == id);
        if (skill == null) return NotFound();
        if (!MayWrite(skill.OrganizationId)) return SharedEntry();
        if (string.IsNullOrWhiteSpace(dto.Name)) return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "name is required."));

        skill.Name = dto.Name.Trim();
        skill.Description = dto.Description;
        skill.Category = dto.Category;
        skill.Issuer = dto.Issuer;
        skill.ValidityMonths = dto.ValidityMonths;
        await _context.SaveChangesAsync();
        return Ok(ToDto(skill));
    }

    /// <summary>Deletes a catalogue entry and every certification of it.</summary>
    [HttpDelete("catalog/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.SkillsManagement)]
    public async Task<ActionResult> DeleteSkillDefinition(Guid id)
    {
        var skill = await _context.SkillDefinitions.FirstOrDefaultAsync(s => s.Id == id);
        if (skill == null) return NotFound();
        if (!MayWrite(skill.OrganizationId)) return SharedEntry();

        // Certifications go with it, including other organizations' certifications of a shared entry.
        _context.PersonnelSkills.RemoveRange(await _context.PersonnelSkills.IgnoreQueryFilters().Where(p => p.SkillId == id).ToListAsync());
        _context.SkillDefinitions.Remove(skill);
        await _context.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>Certifications visible to the caller, optionally of one user, newest first.</summary>
    [HttpGet("user")]
    public async Task<ActionResult<List<PersonnelSkillDto>>> ListPersonnelSkills([FromQuery] string? userId) =>
        Ok(await PersonnelSkillsAsync(string.IsNullOrWhiteSpace(userId) ? null : userId.Trim()));

    [HttpGet("user/{userId}")]
    public async Task<ActionResult<List<PersonnelSkillDto>>> GetUserSkills(string userId) => Ok(await PersonnelSkillsAsync(userId));

    private async Task<List<PersonnelSkillDto>> PersonnelSkillsAsync(string? userId)
    {
        var query = _context.PersonnelSkills.AsNoTracking();
        if (userId != null) query = query.Where(ps => ps.UserId == userId);
        var rows = await query
            .OrderByDescending(ps => ps.CertifiedAt)
            .Select(ps => new PersonnelSkillDto
            {
                Id = ps.Id,
                UserId = ps.UserId,
                SkillId = ps.SkillId,
                SkillCode = ps.Skill != null ? ps.Skill.Code : string.Empty,
                SkillName = ps.Skill != null ? ps.Skill.Name : string.Empty,
                Category = ps.Skill != null ? ps.Skill.Category : SkillCategory.Certification,
                CertifiedAt = ps.CertifiedAt,
                ExpiresAt = ps.ExpiresAt,
                CertificateNumber = ps.CertificateNumber,
                VerifiedBy = ps.VerifiedBy,
                OrganizationId = ps.OrganizationId
            })
            .ToListAsync();

        var userIds = rows.Select(r => r.UserId).Distinct().ToList();
        var names = await _context.AuthUsers.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Name);
        foreach (var row in rows) row.UserName = names.GetValueOrDefault(row.UserId);
        return rows;
    }

    /// <summary>Certifies a user (or renews an existing certification) for a visible catalogue entry.</summary>
    [HttpPost("user")]
    [Authorize(Policy = AuthorizationPolicies.SkillsManagement)]
    public async Task<ActionResult<PersonnelSkillDto>> AssignSkillToUser([FromBody] AssignSkillRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.UserId)) return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "userId is required."));
        if (Scope == TenantScopeMiddleware.NoOrganizationSentinel) return NoOrganization();
        var skill = await _context.SkillDefinitions.FirstOrDefaultAsync(s => s.Id == request.SkillId);
        if (skill == null) return NotFound(new ApiError(ErrorCode.InvalidInput, $"Skill definition with ID '{request.SkillId}' not found."));
        // The certified person is a user of the caller's organisation (a platform administrator: any user), review r9 C-8.
        var userId = request.UserId.Trim();
        var certifiable = Scope == null
            ? await _context.AuthUsers.AsNoTracking().AnyAsync(u => u.Id == userId)
            : await _context.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == userId && m.OrganizationId == Scope);
        if (!certifiable) return BadRequest(new ApiError(ErrorCode.InvalidInput, $"userId '{userId}' is not a user of your organisation."));

        var expiresAt = request.ExpiresAt ?? (skill.ValidityMonths.HasValue ? DateTimeOffset.UtcNow.AddMonths(skill.ValidityMonths.Value) : null);
        var personnelSkill = await _context.PersonnelSkills.FirstOrDefaultAsync(ps => ps.UserId == request.UserId && ps.SkillId == request.SkillId);
        if (personnelSkill == null)
        {
            personnelSkill = new PersonnelSkill
            {
                Id = Guid.NewGuid(),
                UserId = request.UserId,
                SkillId = request.SkillId,
                OrganizationId = skill.OrganizationId ?? Scope
            };
            _context.PersonnelSkills.Add(personnelSkill);
        }
        else if (!MayWrite(personnelSkill.OrganizationId))
        {
            return SharedEntry();
        }
        personnelSkill.CertifiedAt = DateTimeOffset.UtcNow;
        personnelSkill.ExpiresAt = expiresAt;
        personnelSkill.CertificateNumber = request.CertificateNumber ?? personnelSkill.CertificateNumber;
        // Who verified the certification is the caller; only a platform administrator (imports) names someone else.
        personnelSkill.VerifiedBy = Scope == null && !string.IsNullOrWhiteSpace(request.VerifiedBy) ? request.VerifiedBy : User.DisplayNameOrId() ?? personnelSkill.VerifiedBy;
        await _context.SaveChangesAsync();

        return Ok(new PersonnelSkillDto
        {
            Id = personnelSkill.Id,
            UserId = personnelSkill.UserId,
            SkillId = personnelSkill.SkillId,
            SkillCode = skill.Code,
            SkillName = skill.Name,
            Category = skill.Category,
            CertifiedAt = personnelSkill.CertifiedAt,
            ExpiresAt = personnelSkill.ExpiresAt,
            CertificateNumber = personnelSkill.CertificateNumber,
            VerifiedBy = personnelSkill.VerifiedBy,
            OrganizationId = personnelSkill.OrganizationId
        });
    }

    [HttpDelete("user/{personnelSkillId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.SkillsManagement)]
    public async Task<ActionResult> RevokeUserSkill(Guid personnelSkillId)
    {
        var ps = await _context.PersonnelSkills.FirstOrDefaultAsync(p => p.Id == personnelSkillId);
        if (ps == null) return NotFound();
        if (!MayWrite(ps.OrganizationId)) return SharedEntry();

        _context.PersonnelSkills.Remove(ps);
        await _context.SaveChangesAsync();
        return NoContent();
    }

    /// <summary>Users holding every one of the comma-separated skill codes (unexpired).</summary>
    [HttpGet("qualified")]
    public async Task<ActionResult<List<string>>> GetQualifiedUsers([FromQuery] string skillCodes)
    {
        if (string.IsNullOrWhiteSpace(skillCodes)) return Ok(new List<string>());

        var required = skillCodes.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var activeQualifications = await _context.PersonnelSkills
            .AsNoTracking()
            .Include(ps => ps.Skill)
            .Where(ps => (ps.ExpiresAt == null || ps.ExpiresAt > DateTimeOffset.UtcNow) &&
                         required.Contains(ps.Skill!.Code))
            .ToListAsync();

        var qualifiedUserIds = activeQualifications
            .GroupBy(ps => ps.UserId)
            .Where(g => required.All(req => g.Any(s => s.Skill?.Code == req)))
            .Select(g => g.Key)
            .ToList();

        return Ok(qualifiedUserIds);
    }
}
