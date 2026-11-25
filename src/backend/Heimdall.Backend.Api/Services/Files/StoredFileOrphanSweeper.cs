using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.Files;

/// <summary>
/// Deletes <see cref="StoredFile"/>s whose owner no longer exists: ticket attachments of deleted tickets and station
/// models of deleted inventory items (stations removed through a path that does not clean up, cascaded sub-machines,
/// rows deleted in SQL). Owner deletes clean up directly (<see cref="IFileStorageService.DeleteAllAsync"/>); this sweep
/// is the safety net. Runs <see cref="InitialDelay"/> after start, then every <see cref="Interval"/>, across all
/// organizations; files younger than <see cref="GracePeriod"/> are left alone. Idempotent, so several backend
/// instances may run it.
/// </summary>
public sealed class StoredFileOrphanSweeper : BackgroundService
{
    public static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    public static readonly TimeSpan GracePeriod = TimeSpan.FromHours(1);

    /// <summary>Most files deleted per batch (each batch is one query and one save).</summary>
    public const int BatchSize = 200;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly ILogger<StoredFileOrphanSweeper> _logger;

    public StoredFileOrphanSweeper(IServiceScopeFactory scopeFactory, ILogger<StoredFileOrphanSweeper> logger, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, _clock, stoppingToken);
            using var timer = new PeriodicTimer(Interval, _clock);
            do
            {
                try
                {
                    await SweepAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Stored file orphan sweep failed");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Shutdown.
        }
    }

    /// <summary>Deletes every orphaned file older than the grace period; returns how many.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var cutoff = _clock.GetUtcNow() - GracePeriod;
        var total = 0;
        while (true)
        {
            using var scope = _scopeFactory.CreateScope();
            // Unscoped on purpose: orphans of every organization.
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
            var orphans = await db.StoredFiles.IgnoreQueryFilters()
                .Where(f => f.CreatedAt < cutoff)
                .Where(f => (f.Kind == StoredFileKinds.TicketAttachment && !db.MaintenanceTickets.Any(t => t.Id == f.OwnerId))
                         || (f.Kind == StoredFileKinds.StationModel && !db.InventoryItems.Any(i => i.Id == f.OwnerId)))
                .Select(f => new { f.Id, f.Kind, f.OwnerId, f.OrganizationId })
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (orphans.Count == 0) break;

            db.StoredFiles.RemoveRange(orphans.Select(o => new StoredFile { Id = o.Id }));
            await db.SaveChangesAsync(cancellationToken);
            foreach (var orphan in orphans)
            {
                _logger.LogInformation("Deleted orphaned {Kind} file {FileId} of missing owner {OwnerId} (organization {OrganizationId})",
                    orphan.Kind, orphan.Id, orphan.OwnerId, orphan.OrganizationId ?? "-");
            }
            total += orphans.Count;
            if (orphans.Count < BatchSize) break;
        }
        if (total > 0) _logger.LogInformation("Stored file orphan sweep deleted {Count} file(s)", total);
        return total;
    }
}
