using System.Collections.Concurrent;
using Heimdall.Backend.Api.Security;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Hubs;

/// <summary>
/// The hub connections of this backend instance and the session each was opened with (security review r10 C-4, r9 D-7:
/// a hub connection used to keep its groups after sign-out, a ban's session deletion, a membership or role change, so a
/// demoted platform administrator kept receiving every tenant's events). A connection is aborted when the BFF evicts its
/// session (<c>POST api/v1/auth/session/evict</c>, on this instance) and when <see cref="RevalidateAsync"/> finds its
/// session gone, expired, or resolving to another user, role, active organisation or permission set than at connect time
/// (every <see cref="BetterAuthHandler.SessionCacheTtl"/>, <see cref="HubSessionRevalidator"/>; this also reaches
/// connections on other instances and over Server-Sent Events). The client's automatic reconnect authenticates again and
/// joins the groups of the session as it is now. Connections without a session token (the dev builds' anonymous
/// administrator) are not tracked.
/// </summary>
public sealed class HubSessionRegistry
{
    private sealed record Entry(HubCallerContext Context, string Token, string Fingerprint);

    private readonly ConcurrentDictionary<string, Entry> _connections = new(StringComparer.Ordinal);

    /// <summary>Tracked connections.</summary>
    public int Count => _connections.Count;

    /// <summary>
    /// Tracks <paramref name="context"/> with the state of <paramref name="token"/>'s session now. A session that no longer
    /// resolves aborts the connection at once.
    /// </summary>
    public async Task RegisterAsync(HubCallerContext context, string? token, IDbContextFactory<AppDbContext> dbFactory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(token)) return;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var fingerprints = await FingerprintsAsync(db, new[] { token }, cancellationToken);
        if (!fingerprints.TryGetValue(token, out var fingerprint))
        {
            context.Abort();
            return;
        }
        _connections[context.ConnectionId] = new Entry(context, token, fingerprint);
    }

    /// <summary>Stops tracking a connection that closed.</summary>
    public void Unregister(string connectionId) => _connections.TryRemove(connectionId, out _);

    /// <summary>Aborts every connection opened with <paramref name="token"/>'s session; returns how many.</summary>
    public int AbortSession(string? token)
    {
        if (string.IsNullOrEmpty(token)) return 0;
        var aborted = 0;
        foreach (var (id, entry) in _connections)
        {
            if (!string.Equals(entry.Token, token, StringComparison.Ordinal)) continue;
            if (_connections.TryRemove(id, out _)) aborted++;
            entry.Context.Abort();
        }
        return aborted;
    }

    /// <summary>
    /// Aborts the connections whose session is gone, expired or resolves differently than at connect time; returns how many.
    /// </summary>
    public async Task<int> RevalidateAsync(IDbContextFactory<AppDbContext> dbFactory, CancellationToken cancellationToken = default)
    {
        var entries = _connections.ToArray();
        if (entries.Length == 0) return 0;
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var current = await FingerprintsAsync(db, entries.Select(e => e.Value.Token).Distinct(StringComparer.Ordinal).ToList(), cancellationToken);
        var aborted = 0;
        foreach (var (id, entry) in entries)
        {
            if (current.TryGetValue(entry.Token, out var now) && string.Equals(now, entry.Fingerprint, StringComparison.Ordinal)) continue;
            if (_connections.TryRemove(id, out _)) aborted++;
            entry.Context.Abort();
        }
        return aborted;
    }

    /// <summary>
    /// What a session resolves to, as <see cref="BetterAuthHandler"/> resolves it (user, role, active organisation while the
    /// user is still a member of it, explicit permissions), per token; tokens without a live session are missing.
    /// </summary>
    private static async Task<Dictionary<string, string>> FingerprintsAsync(AppDbContext db, IReadOnlyCollection<string> tokens, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await db.AuthSessions.AsNoTracking()
            .Where(s => tokens.Contains(s.Token) && s.ExpiresAt > now)
            .Select(s => new
            {
                s.Token,
                s.UserId,
                s.User.Role,
                s.User.Permissions,
                OrgId = s.ActiveOrganizationId != null
                        && db.AuthMembers.Any(m => m.UserId == s.UserId && m.OrganizationId == s.ActiveOrganizationId)
                    ? s.ActiveOrganizationId
                    : null
            })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Token, r => string.Join('\n', r.UserId, r.Role ?? string.Empty, r.OrgId ?? string.Empty,
            string.Join(',', BetterAuthHandler.PermissionClaims(r.Permissions).Select(c => c.Value).Order(StringComparer.Ordinal))), StringComparer.Ordinal);
    }
}

/// <summary>Runs <see cref="HubSessionRegistry.RevalidateAsync"/> every <see cref="BetterAuthHandler.SessionCacheTtl"/>.</summary>
public sealed class HubSessionRevalidator : BackgroundService
{
    private readonly HubSessionRegistry _registry;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<HubSessionRevalidator> _logger;

    // The database factory is a scoped service (tenant-aware): resolved in a scope per round.
    public HubSessionRevalidator(HubSessionRegistry registry, IServiceScopeFactory scopes, ILogger<HubSessionRevalidator> logger)
    {
        _registry = registry;
        _scopes = scopes;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(BetterAuthHandler.SessionCacheTtl);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = _scopes.CreateAsyncScope();
                var aborted = await _registry.RevalidateAsync(scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>(), stoppingToken);
                if (aborted > 0) _logger.LogInformation("Closed {Count} hub connection(s) whose session ended or changed", aborted);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Revalidating hub sessions failed; retrying on the next tick");
            }
        }
    }
}
