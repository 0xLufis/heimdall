using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.LuaAccess;

/// <summary>
/// Once per start: premade (seeded) scripts without a run-as user run as the system user
/// (<see cref="LuaSystemUser"/>) instead of staying restricted. Only rows whose <c>created_by</c> is a seeder's
/// marker, that were never saved since (<c>updated_at</c> = <c>created_at</c>) and whose run-as user is empty are
/// touched; scripts people saved keep their run-as user, and scripts people wrote that have none keep the restricted
/// behaviour. Idempotent, so several instances may run it.
/// </summary>
public sealed class LuaPremadeScriptBackfill : BackgroundService
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<LuaPremadeScriptBackfill> _logger;

    public LuaPremadeScriptBackfill(IServiceScopeFactory scopes, ILogger<LuaPremadeScriptBackfill> logger)
    {
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = _scopes.CreateAsyncScope();
            var assigned = await ApplyAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), stoppingToken);
            if (assigned > 0)
            {
                _logger.LogInformation("{Count} premade Lua script(s) without a run-as user now run as the system user '{SystemUser}'", assigned, LuaSystemUser.Id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The database may be unreachable or not migrated yet: the scripts stay restricted until the next start.
            _logger.LogWarning(ex, "Assigning the system user to premade Lua scripts failed; they stay restricted until the next start");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    /// <summary>Assigns the system user to the premade scripts without a run-as user; returns how many.</summary>
    public static async Task<int> ApplyAsync(AppDbContext db, CancellationToken cancellationToken = default)
    {
        var markers = LuaSystemUser.PremadeCreatedBy;
        var candidates = await db.LuaScripts.IgnoreQueryFilters()
            .Where(s => (s.RunAsUserId == null || s.RunAsUserId == "") && s.CreatedBy != null && markers.Contains(s.CreatedBy) && s.UpdatedAt == s.CreatedAt)
            .ToListAsync(cancellationToken);
        var assigned = candidates.Count(LuaSystemUser.TryAssign);
        if (assigned > 0) await db.SaveChangesAsync(cancellationToken);
        return assigned;
    }
}
