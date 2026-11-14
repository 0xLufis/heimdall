#if HEIMDALL_DEV
// Dev-only (HEIMDALL_DEV, Directory.Build.props): a release build does not contain the anonymous dev administrator.
namespace App.Backend.Api.Security;

using System.Security.Claims;
using App.Contracts.Configuration;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The anonymous "Dev Administrator": full-privilege principal for requests without a valid session, for local
/// development and the test host only. Active in the Test environment, and in Development unless dev features
/// are switched off (<c>HEIMDALL_ENABLE_DEV=false</c>, the kill switch every dev shortcut honours). Never in any
/// other environment, and not compiled into release builds.
/// </summary>
public sealed class DevAdministratorFallback : IAnonymousPrincipalFallback
{
    public const string DevAdminUserId = "dev-admin-id";

    private readonly Microsoft.AspNetCore.Hosting.IWebHostEnvironment _environment;
    private readonly BackendFeatureFlags? _featureFlags;
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger _logger;

    public DevAdministratorFallback(
        Microsoft.AspNetCore.Hosting.IWebHostEnvironment environment,
        BackendFeatureFlags? featureFlags,
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger logger)
    {
        _environment = environment;
        _featureFlags = featureFlags;
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    private bool Enabled =>
        _environment.IsEnvironment("Test")
        || (_environment.IsDevelopment() && (_featureFlags?.EnableDevFeatures ?? true));

    public async Task<IReadOnlyList<Claim>?> ResolveAsync(bool ensureProfile, CancellationToken cancellationToken)
    {
        if (!Enabled) return null;

        if (ensureProfile)
        {
            try
            {
                await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
                var devUser = await dbContext.AuthUsers.FindAsync(new object[] { DevAdminUserId }, cancellationToken);
                if (devUser == null)
                {
                    dbContext.AuthUsers.Add(new AuthUser
                    {
                        Id = DevAdminUserId,
                        Name = "Dev Administrator",
                        Email = "admin@heimdall.local",
                        Role = HeimdallRoles.SystemAdmin
                    });
                    await dbContext.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception ex)
            {
                // Dev bypass only: authentication still succeeds; FK-bound writes by the dev admin may fail later.
                _logger.LogWarning(ex, "Could not ensure the dev admin user row exists");
            }
        }

        return new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, DevAdminUserId),
            new(ClaimTypes.Email, "admin@heimdall.local"),
            new(ClaimTypes.Name, "Dev Administrator"),
            new(ClaimTypes.Role, HeimdallRoles.Admin),
            new(ClaimTypes.Role, HeimdallRoles.SystemAdmin),
            new(ClaimTypes.Role, HeimdallRoles.Technician),
            new(ClaimTypes.Role, HeimdallRoles.Engineer),
            new(ClaimTypes.Role, HeimdallRoles.LeadEngineer),
            new(ClaimTypes.Role, HeimdallRoles.ControlsEngineer),
            new(TenantScopeMiddleware.OrgClaimType, "Heimdall Root")
        };
    }
}
#endif
