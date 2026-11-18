using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Services.Retention;

/// <summary>
/// Hourly retention sweep of tables that otherwise grow without bound (all organisations; the sweep is not a tenant
/// request). Agent commands (<c>queued_agent_commands</c>): a command that left the queue (delivered, or dropped as
/// expired) is deleted <c>AgentCommands:RetentionDays</c> (default <see cref="DefaultCommandRetentionDays"/>) after it was
/// queued and delivered; a command no agent ever fetched (a dead or replaced PC) is deleted once it has been expired for
/// that long. Commands without an expiry that were never delivered stay (nothing says they are dead).
/// </summary>
public sealed class RetentionSweeper : BackgroundService
{
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);
    public const int DefaultCommandRetentionDays = 90;
    public const string CommandRetentionConfigKey = "AgentCommands:RetentionDays";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RetentionSweeper> _logger;
    private readonly TimeProvider _clock;

    /// <summary>Days processed and expired agent commands are kept.</summary>
    public int CommandRetentionDays { get; }

    public RetentionSweeper(IServiceScopeFactory scopeFactory, ILogger<RetentionSweeper> logger, IConfiguration? configuration = null, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        CommandRetentionDays = Days(configuration, CommandRetentionConfigKey, DefaultCommandRetentionDays);
    }

    /// <summary>The configured value when it is a positive whole number, else <paramref name="fallback"/>.</summary>
    public static int Days(IConfiguration? configuration, string key, int fallback) =>
        int.TryParse(configuration?[key], out var configured) && configured > 0 ? configured : fallback;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SweepInterval, _clock);
        try
        {
            do
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Retention sweep failed; retrying in {Interval}", SweepInterval);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    /// <summary>One sweep; returns the rows deleted per table.</summary>
    public async Task<RetentionSweepResult> SweepAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var commandCutoff = now - TimeSpan.FromDays(CommandRetentionDays);

        var commands = await DeleteAsync(db, db.QueuedAgentCommands.IgnoreQueryFilters().Where(c =>
            (c.IsProcessed && c.CreatedAt < commandCutoff && (c.DeliveredAt == null || c.DeliveredAt < commandCutoff))
            || (!c.IsProcessed && c.ExpiresAt != null && c.ExpiresAt < commandCutoff)), cancellationToken);
        if (commands > 0)
        {
            _logger.LogInformation("Deleted {Count} agent commands processed or expired before {Cutoff:O} ({Key} {Days})",
                commands, commandCutoff, CommandRetentionConfigKey, CommandRetentionDays);
        }
        return new RetentionSweepResult(commands);
    }

    /// <summary>One DELETE on PostgreSQL; tracked removal otherwise (tests).</summary>
    private static async Task<int> DeleteAsync<T>(AppDbContext db, IQueryable<T> rows, CancellationToken cancellationToken) where T : class
    {
        if (db.Database.IsRelational()) return await rows.ExecuteDeleteAsync(cancellationToken);
        var expired = await rows.ToListAsync(cancellationToken);
        db.RemoveRange(expired);
        await db.SaveChangesAsync(cancellationToken);
        return expired.Count;
    }
}

/// <summary>Rows one <see cref="RetentionSweeper.SweepAsync"/> deleted.</summary>
/// <param name="AgentCommands">Processed or long-expired agent commands.</param>
public sealed record RetentionSweepResult(int AgentCommands);
