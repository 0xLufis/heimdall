using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// Polls external trackers for the status of linked tasks whose ticket is not closed yet. Each enabled connection
/// is due after its <see cref="TaskTrackerConnection.PollIntervalSeconds"/> (at least 60 s; connections with
/// webhooks at most every 30 minutes, as a safety net for lost deliveries). A connection that fails (unreachable,
/// credentials refused) backs off exponentially, up to six hours, and records the error for the integrations page.
/// Native board tasks are never polled: their changes reach the links instantly.
/// </summary>
public sealed class TaskLinkStatusPoller : BackgroundService
{
    /// <summary>Time between two scheduling rounds.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan WebhookSafetyInterval = TimeSpan.FromMinutes(30);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(6);
    /// <summary>Distinct tasks read per connection and round.</summary>
    public const int MaxTasksPerRound = 200;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TaskLinkStatusPoller> _logger;
    private readonly TimeProvider _clock;

    public TaskLinkStatusPoller(IServiceScopeFactory scopeFactory, ILogger<TaskLinkStatusPoller> logger, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Tick, _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await PollDueAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Task link status poll failed");
            }
        }
    }

    /// <summary>The effective interval of a connection (without backoff).</summary>
    public static TimeSpan IntervalOf(TaskTrackerConnection connection)
    {
        var interval = TimeSpan.FromSeconds(Math.Max(connection.PollIntervalSeconds, (int)MinInterval.TotalSeconds));
        return connection.WebhooksEnabled && interval < WebhookSafetyInterval ? WebhookSafetyInterval : interval;
    }

    /// <summary>The delay after <paramref name="failures"/> consecutive failures: interval x 2^failures, at most <see cref="MaxBackoff"/>.</summary>
    public static TimeSpan BackoffOf(TaskTrackerConnection connection, int failures)
    {
        var interval = IntervalOf(connection);
        var factor = Math.Pow(2, Math.Min(failures, 16));
        var delay = TimeSpan.FromSeconds(interval.TotalSeconds * factor);
        return delay > MaxBackoff ? MaxBackoff : delay;
    }

    /// <summary>Polls every due connection once; returns the number of connections polled.</summary>
    public async Task<int> PollDueAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        List<Guid> due;
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            due = await db.TaskTrackerConnections.IgnoreQueryFilters().AsNoTracking()
                .Where(c => c.Enabled && (c.NextPollAt == null || c.NextPollAt <= now))
                .Select(c => c.Id)
                .ToListAsync(cancellationToken);
        }
        foreach (var id in due)
        {
            await PollConnectionAsync(id, cancellationToken);
        }
        return due.Count;
    }

    /// <summary>Polls one connection (its own scope): reads each open linked task, applies the statuses, schedules the next poll.</summary>
    public async Task PollConnectionAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var links = scope.ServiceProvider.GetRequiredService<TicketTaskLinkService>();
        var connection = await db.TaskTrackerConnections.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == connectionId, cancellationToken);
        if (connection == null || !connection.Enabled) return;

        var now = _clock.GetUtcNow();
        // Tasks of tickets that are not closed (done ones too: a task can be reopened in the tracker).
        var keys = await db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.ConnectionId == connectionId && l.MaintenanceTicket != null && l.MaintenanceTicket.Status != "Closed")
            .Select(l => l.ExternalKey)
            .Distinct()
            .Take(MaxTasksPerRound)
            .ToListAsync(cancellationToken);

        try
        {
            var provider = links.ProviderFor(connection.Provider);
            var snapshots = new List<ExternalTaskSnapshot>();
            var missing = new List<string>();
            foreach (var key in keys)
            {
                var snapshot = await provider.GetTaskAsync(connection, key, cancellationToken);
                if (snapshot == null) missing.Add(key);
                else snapshots.Add(snapshot);
            }
            if (missing.Count > 0)
            {
                var gone = await db.TicketTaskLinks.IgnoreQueryFilters()
                    .Where(l => l.ConnectionId == connectionId && missing.Contains(l.ExternalKey)).ToListAsync(cancellationToken);
                foreach (var link in gone) TicketTaskLinkService.MarkMissing(link, now);
            }
            if (snapshots.Count > 0)
            {
                await links.ApplyFromConnectionAsync(connection, snapshots, $"{connection.Name} (sync)", cancellationToken);
            }
            connection.ConsecutiveFailures = 0;
            connection.LastError = null;
            connection.NextPollAt = now + IntervalOf(connection);
        }
        catch (TaskTrackerException ex)
        {
            connection.ConsecutiveFailures++;
            connection.LastError = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(ex.Message, 1024);
            connection.NextPollAt = now + BackoffOf(connection, connection.ConsecutiveFailures);
            _logger.LogWarning("Task tracker {Connection} poll failed ({Failures} in a row), next try {Next}: {Error}",
                connection.Name, connection.ConsecutiveFailures, connection.NextPollAt, ex.Message);
        }
        connection.LastPolledAt = now;
        await db.SaveChangesAsync(cancellationToken);
    }
}
