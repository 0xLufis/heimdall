using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.Retention;

/// <summary>
/// Hourly retention sweep of tables that otherwise grow without bound (all organisations; the sweep is not a tenant
/// request). Agent commands (<c>queued_agent_commands</c>): a command that left the queue (delivered, or dropped as
/// expired) is deleted <c>AgentCommands:RetentionDays</c> (default <see cref="DefaultCommandRetentionDays"/>) after it was
/// queued and delivered; a command no agent ever fetched (a dead or replaced PC) is deleted once it has been expired for
/// that long. Commands without an expiry that were never delivered stay (nothing says they are dead). Audit rows
/// (<c>audit_logs</c>) older than <c>Audit:RetentionDays</c> (default <see cref="DefaultAuditRetentionDays"/>) and agent
/// events (<c>agent_events</c>) older than <c>AgentEvents:RetentionDays</c> (default <see cref="DefaultAgentEventRetentionDays"/>)
/// are deleted too. Audit rows are append-only in PostgreSQL (<see cref="Heimdall.Shared.Data.DatabaseObjects.AuditLogAppendOnlyTrigger"/>): the sweep is the one
/// writer that marks its transaction (<see cref="Heimdall.Shared.Data.DatabaseObjects.AuditLogAppendOnlyTrigger.RetentionSetting"/>) so the
/// trigger lets its DELETE through.
/// </summary>
public sealed class RetentionSweeper : BackgroundService
{
    public static readonly TimeSpan SweepInterval = TimeSpan.FromHours(1);
    public const int DefaultCommandRetentionDays = 90;
    public const string CommandRetentionConfigKey = "AgentCommands:RetentionDays";
    public const int DefaultAuditRetentionDays = 365;
    public const string AuditRetentionConfigKey = "Audit:RetentionDays";
    public const int DefaultAgentEventRetentionDays = 90;
    public const string AgentEventRetentionConfigKey = "AgentEvents:RetentionDays";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RetentionSweeper> _logger;
    private readonly TimeProvider _clock;

    /// <summary>Days processed and expired agent commands are kept.</summary>
    public int CommandRetentionDays { get; }

    /// <summary>Days audit rows are kept.</summary>
    public int AuditRetentionDays { get; }

    /// <summary>Days agent events are kept.</summary>
    public int AgentEventRetentionDays { get; }

    public RetentionSweeper(IServiceScopeFactory scopeFactory, ILogger<RetentionSweeper> logger, IConfiguration? configuration = null, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        CommandRetentionDays = Days(configuration, CommandRetentionConfigKey, DefaultCommandRetentionDays);
        AuditRetentionDays = Days(configuration, AuditRetentionConfigKey, DefaultAuditRetentionDays);
        AgentEventRetentionDays = Days(configuration, AgentEventRetentionConfigKey, DefaultAgentEventRetentionDays);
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

        var eventCutoff = (now - TimeSpan.FromDays(AgentEventRetentionDays)).UtcDateTime;
        var events = await DeleteAsync(db, db.AgentEvents.IgnoreQueryFilters().Where(e => e.Timestamp < eventCutoff), cancellationToken);
        if (events > 0)
        {
            _logger.LogInformation("Deleted {Count} agent events older than {Cutoff:O} ({Key} {Days})", events, eventCutoff, AgentEventRetentionConfigKey, AgentEventRetentionDays);
        }

        var auditCutoff = now - TimeSpan.FromDays(AuditRetentionDays);
        var audit = await DeleteAuditAsync(db, auditCutoff, cancellationToken);
        if (audit > 0)
        {
            _logger.LogInformation("Deleted {Count} audit rows older than {Cutoff:O} ({Key} {Days})", audit, auditCutoff, AuditRetentionConfigKey, AuditRetentionDays);
        }
        return new RetentionSweepResult(commands, events, audit);
    }

    /// <summary>
    /// Deletes audit rows older than <paramref name="cutoff"/>. On PostgreSQL in a transaction that first sets
    /// <see cref="Heimdall.Shared.Data.DatabaseObjects.AuditLogAppendOnlyTrigger.RetentionSetting"/> (transaction-local), the only way past the
    /// append-only trigger.
    /// </summary>
    public static async Task<int> DeleteAuditAsync(AppDbContext db, DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        var expired = db.AuditLogs.IgnoreQueryFilters().Where(a => a.Timestamp < cutoff);
        if (!db.Database.IsRelational()) return await DeleteAsync(db, expired, cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT set_config({0}, 'on', true)",
            [Heimdall.Shared.Data.DatabaseObjects.AuditLogAppendOnlyTrigger.RetentionSetting], cancellationToken);
        var deleted = await expired.ExecuteDeleteAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return deleted;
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
/// <param name="AgentEvents">Agent events older than their retention.</param>
/// <param name="AuditRows">Audit rows older than their retention.</param>
public sealed record RetentionSweepResult(int AgentCommands, int AgentEvents = 0, int AuditRows = 0);
