using App.Backend.Api.Hubs;
using App.Contracts.Caching;
using App.Infrastructure.Services.Escalations;
using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Escalations;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Backend.Api.Services.Escalations;

/// <summary>Configuration of <see cref="TicketEscalationRunner"/> (section <c>Escalations:Runner</c>).</summary>
public sealed class TicketEscalationRunnerOptions
{
    public const string SectionName = "Escalations:Runner";

    /// <summary>False turns automatic escalation off on this instance (manual escalation keeps working).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds between rounds.</summary>
    public int TickSeconds { get; set; } = 30;

    /// <summary>Most tickets looked at per round (oldest first).</summary>
    public int BatchSize { get; set; } = 5000;

    /// <summary>Lease owner name; default machine:pid:random.</summary>
    public string? InstanceId { get; set; }

    public TimeSpan Tick => TimeSpan.FromSeconds(Math.Clamp(TickSeconds, 5, 3600));

    /// <summary>How long a round's claim holds: three rounds, at least a minute (a dead leader is replaced after that).</summary>
    public TimeSpan LeaseDuration => TimeSpan.FromSeconds(Math.Max(60, 3 * Tick.TotalSeconds));
}

/// <summary>What one round did.</summary>
public sealed record EscalationRoundResult(bool Leader, int Evaluated, int Escalated, int Closed);

/// <summary>
/// Applies the escalation matrix to open tickets. Every <see cref="TicketEscalationRunnerOptions.TickSeconds"/> one
/// instance (the holder of the <c>escalation_runner_leases</c> row, claimed and renewed with an optimistic-concurrency
/// update, taken over once it lapses) looks at every unresolved ticket and every still-escalated resolved one:
/// <list type="bullet">
///   <item>a resolved or closed ticket that is still escalated gets its escalation closed (history: Closed);</item>
///   <item>an open ticket whose highest due level (time since creation against its matrix row; nothing while Pending
///   when the matrix suspends) is above its <see cref="MaintenanceTicket.EscalationLevel"/> is raised to that level,
///   with the cell's target resolved to people and handover, and a history event (source Matrix).</item>
/// </list>
/// The level only goes up and each ticket/level pair has at most one matrix event (unique index), so a round is
/// idempotent and two instances can never raise the same level twice. Changed tickets are announced over SignalR.
/// </summary>
public sealed class TicketEscalationRunner : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TicketEscalationRunnerOptions _options;
    private readonly ILogger<TicketEscalationRunner> _logger;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly TimeProvider _clock;

    public TicketEscalationRunner(
        IServiceScopeFactory scopeFactory,
        IOptions<TicketEscalationRunnerOptions> options,
        ILogger<TicketEscalationRunner> logger,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null,
        TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
        _hub = hub;
        _clock = clock ?? TimeProvider.System;
        InstanceId = string.IsNullOrWhiteSpace(_options.InstanceId)
            ? $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}"
            : _options.InstanceId!;
    }

    public string InstanceId { get; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Automatic ticket escalation is disabled on this instance (Escalations:Runner:Enabled = false)");
            return;
        }
        using var timer = new PeriodicTimer(_options.Tick, _clock);
        string? lastFailure = null;
        do
        {
            try
            {
                await TickAsync(stoppingToken);
                lastFailure = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The same failure every round (e.g. the migration not applied yet) is logged once.
                if (ex.Message == lastFailure) _logger.LogDebug(ex, "Escalation round failed again");
                else _logger.LogWarning(ex, "Escalation round failed");
                lastFailure = ex.Message;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One round: claims (or renews) the lease and, as leader, applies the matrix.</summary>
    public async Task<EscalationRoundResult> TickAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        if (!await TryClaimLeaseAsync(now, cancellationToken)) return new EscalationRoundResult(false, 0, 0, 0);

        // Read without tracking; only tickets that change are loaded again and written, one at a time.
        List<MaintenanceTicket> candidates;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.CurrentOrganizationId = null;
            candidates = await db.MaintenanceTickets.IgnoreQueryFilters().AsNoTracking()
                .Where(t => (t.Status != "Resolved" && t.Status != "Closed") || t.IsEscalated)
                .OrderBy(t => t.CreatedAt)
                .Take(Math.Max(1, _options.BatchSize))
                .ToListAsync(cancellationToken);
        }

        var matrices = new Dictionary<string, (EscalationMatrixDefinition Matrix, int Version)>(StringComparer.Ordinal);
        var escalated = 0;
        var closed = 0;
        var changed = new List<MaintenanceTicket>();
        foreach (var candidate in candidates)
        {
            var key = TicketEscalationService.KeyOf(candidate.OrganizationId);
            if (!matrices.TryGetValue(key, out var matrix))
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                matrices[key] = matrix = await new TicketEscalationService(db, _clock).MatrixForAsync(candidate.OrganizationId, cancellationToken);
            }
            if (!NeedsChange(candidate, matrix.Matrix, now)) continue;

            var result = await ApplyAsync(candidate.Id, matrix.Matrix, matrix.Version, cancellationToken);
            if (result.Ticket == null) continue;
            if (result.Action == TicketEscalationActions.Closed) closed++;
            else escalated++;
            changed.Add(result.Ticket);
        }

        await RecordRoundAsync(now, escalated, closed, cancellationToken);
        if (changed.Count > 0) await AnnounceAsync(changed);
        if (escalated + closed > 0)
        {
            _logger.LogInformation("Escalation round: {Escalated} raised, {Closed} closed of {Evaluated} tickets", escalated, closed, candidates.Count);
        }
        return new EscalationRoundResult(true, candidates.Count, escalated, closed);
    }

    /// <summary>The cheap, read-only check whether <see cref="TicketEscalationService.ApplyMatrixAsync"/> would change the ticket.</summary>
    public static bool NeedsChange(MaintenanceTicket ticket, EscalationMatrixDefinition matrix, DateTimeOffset now)
    {
        if (TicketEscalationState.IsResolvedStatus(ticket.Status)) return ticket.IsEscalated;
        if (matrix.SuspendWhilePending && TicketEscalationState.IsPendingStatus(ticket.Status)) return false;
        return EscalationMatrixEvaluator.Evaluate(matrix, ticket.Priority, ticket.IsLineStop, ticket.CreatedAt, now).DueLevel > ticket.EscalationLevel;
    }

    private async Task<(MaintenanceTicket? Ticket, string? Action)> ApplyAsync(Guid ticketId, EscalationMatrixDefinition matrix, int version, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.CurrentOrganizationId = null;
        var ticket = await db.MaintenanceTickets.IgnoreQueryFilters().FirstOrDefaultAsync(t => t.Id == ticketId, cancellationToken);
        if (ticket == null) return (null, null);
        var service = new TicketEscalationService(db, _clock);
        var action = await service.ApplyMatrixAsync(ticket, matrix, version, cancellationToken);
        if (action == null) return (null, null);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return (ticket, action);
        }
        catch (DbUpdateException ex)
        {
            // Another writer got there first (unique ticket/level matrix event, or the ticket changed): next round decides again.
            _logger.LogDebug(ex, "Escalation of ticket {TicketId} not saved", ticketId);
            return (null, null);
        }
    }

    /// <summary>Takes the lease when it is free or lapsed, or renews this instance's; false when another instance holds it.</summary>
    public async Task<bool> TryClaimLeaseAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var lease = await db.EscalationRunnerLeases.FirstOrDefaultAsync(l => l.Name == EscalationRunnerLease.EscalationRunnerName, cancellationToken);
        if (lease == null)
        {
            db.EscalationRunnerLeases.Add(new EscalationRunnerLease
            {
                Name = EscalationRunnerLease.EscalationRunnerName,
                LeaseOwner = InstanceId,
                LeaseExpiresAt = now + _options.LeaseDuration
            });
        }
        else
        {
            if (lease.LeaseOwner != InstanceId && lease.LeaseExpiresAt is { } expires && expires > now) return false;
            lease.LeaseOwner = InstanceId;
            lease.LeaseExpiresAt = now + _options.LeaseDuration;
            lease.Version = Guid.NewGuid();
        }
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException)
        {
            // Concurrency conflict (another instance renewed or claimed first) or a duplicate first insert.
            return false;
        }
    }

    /// <summary>Releases the lease (shutdown), so another instance takes over without waiting for it to lapse.</summary>
    public async Task ReleaseLeaseAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var lease = await db.EscalationRunnerLeases.FirstOrDefaultAsync(l => l.Name == EscalationRunnerLease.EscalationRunnerName, cancellationToken);
        if (lease == null || lease.LeaseOwner != InstanceId) return;
        lease.LeaseOwner = null;
        lease.LeaseExpiresAt = null;
        lease.Version = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Someone else took it meanwhile.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (!_options.Enabled) return;
        try
        {
            await ReleaseLeaseAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Escalation lease not released on shutdown");
        }
    }

    private async Task RecordRoundAsync(DateTimeOffset now, int escalated, int closed, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var lease = await db.EscalationRunnerLeases.FirstOrDefaultAsync(l => l.Name == EscalationRunnerLease.EscalationRunnerName, cancellationToken);
        if (lease == null || lease.LeaseOwner != InstanceId) return;
        lease.LastRunAt = now;
        lease.LastRunEscalations = escalated;
        lease.LastRunClosures = closed;
        lease.Version = Guid.NewGuid();
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Lost the lease meanwhile; the heartbeat is informational.
        }
    }

    private async Task AnnounceAsync(List<MaintenanceTicket> tickets)
    {
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            if (scope.ServiceProvider.GetService<ICacheService>() is { } cache)
            {
                await cache.InvalidateNamespaceAsync(CacheKeyFactory.Tickets.Namespace);
                await cache.InvalidateNamespaceAsync(CacheKeyFactory.Dashboard.Namespace);
            }
        }
        if (_hub == null) return;
        foreach (var ticket in tickets)
        {
            try
            {
                await MaintenanceHubGroups.ForOrganization(_hub.Clients, ticket.OrganizationId).TicketUpdated(ticket);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Escalation of ticket {TicketId} not announced", ticket.Id);
            }
        }
    }
}
