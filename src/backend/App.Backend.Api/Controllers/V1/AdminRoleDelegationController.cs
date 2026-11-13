using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// The <see cref="AdminRoleDelegationSettings"/> system setting. Platform administrators read and
/// write it; every signed-in user can read the effective value and whether it applies to them (an
/// engineering administrator needs to know whether user creation is delegated to them).
/// A missing row means both switches are off, exactly as <see cref="DynamicSecurityGroupClaimsTransformer"/> applies it.
/// </summary>
[ApiController]
[Route("api/v1/systemsettings/admin-role-delegation")]
public class AdminRoleDelegationController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IMemoryCache? _memoryCache;
    private readonly ILogger<AdminRoleDelegationController> _logger;

    public AdminRoleDelegationController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<AdminRoleDelegationController> logger,
        IMemoryCache? memoryCache = null)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _memoryCache = memoryCache;
    }

    /// <summary>The stored setting; both switches off when it was never saved.</summary>
    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
    public async Task<ActionResult<AdminRoleDelegationSettings>> Get(CancellationToken cancellationToken)
        => Ok(await LoadAsync(cancellationToken));

    /// <summary>
    /// The setting plus what it means for the caller. Any signed-in user may call it; it reveals two
    /// booleans and the caller's own applicability, nothing else.
    /// </summary>
    [HttpGet("effective")]
    [Authorize]
    public async Task<ActionResult<EffectiveAdminRoleDelegationDto>> GetEffective(CancellationToken cancellationToken)
    {
        var settings = await LoadAsync(cancellationToken);
        return Ok(new EffectiveAdminRoleDelegationDto
        {
            HeimdallAdminIsPseudoItAdmin = settings.HeimdallAdminIsPseudoItAdmin,
            AllowEngineeringAdminUserCreation = settings.AllowEngineeringAdminUserCreation,
            PseudoItAdminAppliesToCaller = settings.HeimdallAdminIsPseudoItAdmin
                && AdminRoleDelegationSettings.PseudoItAdminRoles.Any(User.IsInRole),
            UserCreationAppliesToCaller = settings.AllowEngineeringAdminUserCreation
                && AdminRoleDelegationSettings.UserCreationDelegateRoles.Any(User.IsInRole)
        });
    }

    /// <summary>Stores both switches (an omitted switch is stored as off).</summary>
    [HttpPut]
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
    public async Task<ActionResult<AdminRoleDelegationSettings>> Update(
        [FromBody] AdminRoleDelegationSettings settings, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await SettingRows(db).FirstOrDefaultAsync(cancellationToken);
        var actor = User.Identity?.Name ?? HeimdallRoles.SystemAdmin;
        if (row == null)
        {
            row = new SystemSetting
            {
                Key = AdminRoleDelegationSettings.SettingKey,
                Category = AdminRoleDelegationSettings.SettingKey
            };
            db.SystemSettings.Add(row);
        }
        row.ValueJson = settings.ToJson();
        row.UpdatedBy = actor;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(cancellationToken);

        if (_memoryCache != null)
        {
            DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        }
        _logger.LogInformation(
            "Admin role delegation updated by {User}: pseudo IT admin {PseudoItAdmin}, engineering admin user creation {UserCreation}",
            actor, settings.HeimdallAdminIsPseudoItAdmin, settings.AllowEngineeringAdminUserCreation);
        return Ok(settings);
    }

    private async Task<AdminRoleDelegationSettings> LoadAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var row = await SettingRows(db).AsNoTracking().FirstOrDefaultAsync(cancellationToken);
        return AdminRoleDelegationSettings.Parse(row?.ValueJson);
    }

    private static IQueryable<SystemSetting> SettingRows(AppDbContext db) =>
        db.SystemSettings.Where(
            s => s.Category == AdminRoleDelegationSettings.SettingKey || s.Key == AdminRoleDelegationSettings.SettingKey);
}

/// <summary>Response of <c>GET api/v1/systemsettings/admin-role-delegation/effective</c>.</summary>
public sealed class EffectiveAdminRoleDelegationDto
{
    public bool HeimdallAdminIsPseudoItAdmin { get; init; }
    public bool AllowEngineeringAdminUserCreation { get; init; }
    /// <summary>The caller is a Heimdall administrator and currently receives the IT administrator roles.</summary>
    public bool PseudoItAdminAppliesToCaller { get; init; }
    /// <summary>The caller is an engineering administrator and may currently create users.</summary>
    public bool UserCreationAppliesToCaller { get; init; }
}
