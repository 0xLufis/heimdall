using Heimdall.Shared.Data;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Time;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[PlatformModule(PlatformModuleId.Core)]
public class OrganizationController : ControllerBase
{
    private readonly AppDbContext _context;
    private readonly IAuthorizationService? _authorizationService;

    public OrganizationController(AppDbContext context, IAuthorizationService? authorizationService = null)
    {
        _context = context;
        _authorizationService = authorizationService;
    }

    /// <summary>Same definition of "platform administrator" as <see cref="Heimdall.Backend.Api.Security.TenantScopeMiddleware"/>.</summary>
    private async Task<bool> IsPlatformAdminAsync() =>
        _authorizationService != null && User != null &&
        (await _authorizationService.AuthorizeAsync(User, Heimdall.Contracts.Security.AuthorizationPolicies.PlantWideAccess)).Succeeded;

    /// <summary>
    /// Organization directory with member counts. Platform administrators see every organization;
    /// everyone else only the organizations they are a member of. It used to be anonymous and
    /// returned all tenants to any caller.
    /// </summary>
    [HttpGet]
    [Authorize]
    public async Task<ActionResult> GetOrganizations()
    {
        IQueryable<AuthOrganization> visible = _context.AuthOrganizations;
        if (!await IsPlatformAdminAsync())
        {
            var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
            if (string.IsNullOrEmpty(userId)) return Unauthorized();
            visible = visible.Where(o => o.Members.Any(m => m.UserId == userId));
        }

        var rows = await visible
            .Select(o => new { o.Id, o.Name, MemberCount = o.Members.Count })
            .ToListAsync();
        var ids = rows.Select(o => o.Id).ToList();
        var zones = await _context.OrganizationSettings.AsNoTracking()
            .Where(s => ids.Contains(s.OrganizationId))
            .ToDictionaryAsync(s => s.OrganizationId, s => s.TimeZone);
        var orgs = rows.Select(o => new
        {
            id = o.Id,
            name = o.Name,
            slug = o.Id,
            memberCount = o.MemberCount,
            // IANA time zone of the plant; UTC until the organisation chooses one.
            timeZone = OrganizationTimeZones.Normalize(zones.GetValueOrDefault(o.Id)) ?? OrganizationTimeZones.DefaultId
        });
        return Ok(new { success = true, organizations = orgs });
    }

    [HttpGet("my-organizations")]
    [Authorize]
    public async Task<ActionResult<IEnumerable<AuthOrganization>>> GetMyOrganizations()
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var organizations = await _context.AuthMembers
            .Where(m => m.UserId == userId)
            .Include(m => m.Organization)
            .Select(m => m.Organization)
            .ToListAsync();

        return Ok(organizations);
    }

    /// <summary>
    /// An organisation and its members, for members and platform administrators. The members are projected (id, user
    /// id, member role, and the user's id, name, e-mail and role): the user rows' explicit permission grants and ban
    /// state are not part of it (review r9 C-9).
    /// </summary>
    [HttpGet("{id}")]
    [Authorize]
    public async Task<ActionResult<OrganizationDetailDto>> GetOrganization(string id)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var isMember = await _context.AuthMembers
            .AnyAsync(m => m.OrganizationId == id && m.UserId == userId);

        // Platform administrators govern every organization, so they do not need a membership row.
        if (!isMember && !await IsPlatformAdminAsync()) return Forbid();

        var organization = await _context.AuthOrganizations.AsNoTracking()
            .Where(o => o.Id == id)
            .Select(o => new OrganizationDetailDto(o.Id, o.Name, o.Members
                .OrderBy(m => m.UserId)
                .Select(m => new OrganizationMemberDto(m.Id, m.UserId, m.Role, new OrganizationMemberUserDto(m.User.Id, m.User.Name, m.User.Email, m.User.Role)))
                .ToList()))
            .FirstOrDefaultAsync();

        if (organization == null) return NotFound();

        return Ok(organization);
    }

    /// <summary>
    /// The time zone that applies to the caller's requests: the active organisation's, UTC without one
    /// (platform administrators and the plant director outside an organisation, accounts without organisation).
    /// </summary>
    [HttpGet("time-zone")]
    [Authorize]
    public async Task<ActionResult<OrganizationSettingsDto>> GetActiveTimeZone(CancellationToken cancellationToken)
    {
        var organizationId = User.FindFirstValue(TenantScopeMiddleware.OrgClaimType);
        if (string.IsNullOrWhiteSpace(organizationId)) return Ok(new OrganizationSettingsDto { TimeZone = OrganizationTimeZones.DefaultId });
        return Ok(await SettingsOfAsync(organizationId, cancellationToken));
    }

    /// <summary>The organisation's settings (time zone). Members of the organisation and holders of PlantWideAccess.</summary>
    [HttpGet("{id}/settings")]
    [Authorize]
    public async Task<ActionResult<OrganizationSettingsDto>> GetSettings(string id, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _context.AuthOrganizations.AnyAsync(o => o.Id == id, cancellationToken)) return NotFound();
        var isMember = await _context.AuthMembers.AnyAsync(m => m.OrganizationId == id && m.UserId == userId, cancellationToken);
        if (!isMember && !await IsPlatformAdminAsync()) return Forbid();
        return Ok(await SettingsOfAsync(id, cancellationToken));
    }

    /// <summary>
    /// Sets the organisation's IANA time zone (<c>Europe/Berlin</c>, <c>UTC</c>, ...). OrganizationManagement:
    /// holders of PlantWideAccess for every organisation, everyone else for the organisations they are a member of.
    /// </summary>
    [HttpPut("{id}/settings")]
    [Authorize(Policy = AuthorizationPolicies.OrganizationManagement)]
    public async Task<ActionResult<OrganizationSettingsDto>> UpdateSettings(string id, [FromBody] OrganizationSettingsUpdate request, CancellationToken cancellationToken)
    {
        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _context.AuthOrganizations.AnyAsync(o => o.Id == id, cancellationToken)) return NotFound();
        var isMember = await _context.AuthMembers.AnyAsync(m => m.OrganizationId == id && m.UserId == userId, cancellationToken);
        if (!isMember && !await IsPlatformAdminAsync()) return Forbid();

        var timeZone = OrganizationTimeZones.Normalize(request?.TimeZone);
        if (timeZone == null)
        {
            return BadRequest(new { message = $"Unknown time zone '{request?.TimeZone}'. Use an IANA name such as 'Europe/Berlin' or 'UTC'." });
        }

        var settings = await _context.OrganizationSettings.FirstOrDefaultAsync(s => s.OrganizationId == id, cancellationToken);
        var previous = settings?.TimeZone;
        if (settings == null)
        {
            settings = new OrganizationSettings { OrganizationId = id };
            _context.OrganizationSettings.Add(settings);
        }
        settings.TimeZone = timeZone;
        settings.UpdatedAt = DateTimeOffset.UtcNow;
        settings.UpdatedBy = User.Identity?.Name ?? userId;
        if (previous != timeZone)
        {
            _context.AuditLogs.Add(new AuditLog
            {
                UserId = userId,
                UserName = User.Identity?.Name,
                Action = "OrganizationTimeZoneChanged",
                EntityType = nameof(OrganizationSettings),
                EntityId = id,
                OldValuesJson = System.Text.Json.JsonSerializer.Serialize(new { timeZone = previous ?? OrganizationTimeZones.DefaultId }),
                NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new { timeZone })
            });
        }
        // Settings of organisations deleted since (the table has no foreign key into Better-Auth's schema).
        var orphans = await _context.OrganizationSettings
            .Where(s => !_context.AuthOrganizations.Any(o => o.Id == s.OrganizationId))
            .ToListAsync(cancellationToken);
        _context.OrganizationSettings.RemoveRange(orphans.Where(o => o.OrganizationId != id));
        await _context.SaveChangesAsync(cancellationToken);
        return Ok(await SettingsOfAsync(id, cancellationToken));
    }

    private async Task<OrganizationSettingsDto> SettingsOfAsync(string organizationId, CancellationToken cancellationToken)
    {
        var settings = await _context.OrganizationSettings.AsNoTracking().FirstOrDefaultAsync(s => s.OrganizationId == organizationId, cancellationToken);
        var zoneId = OrganizationTimeZones.Normalize(settings?.TimeZone) ?? OrganizationTimeZones.DefaultId;
        var zone = OrganizationTimeZones.ResolveOrUtc(zoneId);
        return new OrganizationSettingsDto
        {
            OrganizationId = organizationId,
            TimeZone = zoneId,
            IsDefault = settings == null,
            UtcOffsetMinutes = (int)zone.GetUtcOffset(DateTimeOffset.UtcNow).TotalMinutes,
            UpdatedAt = settings?.UpdatedAt,
            UpdatedBy = settings?.UpdatedBy
        };
    }

    [HttpGet("all")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.PlantWideAccess)]
    public async Task<ActionResult<IEnumerable<AuthOrganization>>> GetAllOrganizations()
    {
        return await _context.AuthOrganizations.ToListAsync();
    }
}

/// <summary>Settings of an organisation as the API returns them.</summary>
public sealed class OrganizationSettingsDto
{
    /// <summary>Null for the caller-scoped read when the caller has no active organisation.</summary>
    public string? OrganizationId { get; set; }
    /// <summary>IANA time zone id; <c>UTC</c> by default.</summary>
    public string TimeZone { get; set; } = OrganizationTimeZones.DefaultId;
    /// <summary>True while the organisation has not chosen a zone.</summary>
    public bool IsDefault { get; set; } = true;
    /// <summary>The zone's offset from UTC right now, in minutes (changes with daylight saving).</summary>
    public int UtcOffsetMinutes { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
}

public sealed class OrganizationSettingsUpdate
{
    public string? TimeZone { get; set; }
}

/// <summary>An organisation with its members (<c>GET api/v1/Organization/{id}</c>).</summary>
public sealed record OrganizationDetailDto(string Id, string Name, IReadOnlyList<OrganizationMemberDto> Members);

/// <summary>A membership: its id, the user, and the member role in the organisation (owner / admin / member).</summary>
public sealed record OrganizationMemberDto(string Id, string UserId, string Role, OrganizationMemberUserDto User);

/// <summary>What the member list shows of a user: no permission grants, no ban state.</summary>
public sealed record OrganizationMemberUserDto(string Id, string Name, string Email, string? Role);
