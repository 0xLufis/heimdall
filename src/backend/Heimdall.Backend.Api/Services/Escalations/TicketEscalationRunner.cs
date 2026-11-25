using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Caching;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Heimdall.Backend.Api.Services.Escalations;

/// <summary>Configuration of <see cref="TicketEscalationRunner"/> (section <c>Escalations:Runner</c>).</summary>
public sealed class TicketEscalationRunnerOptions
{
    public const string SectionName = "Escalations:Runner";

    /// <summary>False turns automatic escalation off on this instance (manual escalation keeps working).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Seconds between rounds.</summary>
    public int TickSeconds { get; set; } = 30;

    /// <summary>
    /// Tickets read per page. A round pages through every candidate (oldest first), so this bounds memory, not
    /// how many tickets a round covers.
    /// </summary>
    public int BatchSize { get; set; } = 1000;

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
/// update, taken over once it lapses) pages through every unresolved ticket and every still-escalated resolved one,
/// renewing its lease while a long round runs (and stopping the round when it lost it):
/// <list type="bullet">
///   <item>a resolved or closed ticket that is still escalated gets its escalation closed (history: Closed);</item>
///   <item>an open ticket with a due level (time since creation against its matrix row; nothing while Pending when
///   the matrix suspends) above its <see cref="MaintenanceTicket.EscalationLevel"/> that the matrix has not announced
///   for it yet is raised to the highest such level, with the cell's target resolved to people and handover, and a
///   history event (source Matrix). A ticket that a person escalated to a level below one the matrix already
///   announced stays there until the next level is due.</item>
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

        // Read without tracking, a page at a time (keyset on creation time and id, so tickets created or changed
        // meanwhile neither repeat nor hide others); only tickets that change are loaded again and written.
        var matrices = new Dictionary<string, (EscalationMatrixDefinition Matrix, int Version)>(StringComparer.Ordinal);
        var evaluated = 0;
        var escalated = 0;
        var closed = 0;
        var changed = new List<MaintenanceTicket>();
        var pageSize = Math.Max(1, _options.BatchSize);
        var leaseRenewedAt = now;
        var stillLeader = true;
        DateTimeOffset? afterCreatedAt = null;
        var afterId = Guid.Empty;
        while (stillLeader)
        {
            List<MaintenanceTicket> candidates;
            Dictionary<Guid, HashSet<int>> announced;
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                db.CurrentOrganizationId = null;
                var query = db.MaintenanceTickets.IgnoreQueryFilters().AsNoTracking()
                    .Where(t => (t.Status != "Resolved" && t.Status != "Closed") || t.IsEscalated);
                if (afterCreatedAt is { } createdAt)
                {
                    var lastId = afterId;
                    query = query.Where(t => t.CreatedAt > createdAt || (t.CreatedAt == createdAt && t.Id.CompareTo(lastId) > 0));
                }
                candidates = await query.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).Take(pageSize).ToListAsync(cancellationToken);
                if (candidates.Count == 0) break;

                foreach (var key in candidates.Select(c => c.OrganizationId).Distinct())
                {
                    var matrixKey = TicketEscalationService.KeyOf(key);
                    if (!matrices.ContainsKey(matrixKey)) matrices[matrixKey] = await new TicketEscalationService(db, _clock).MatrixForAsync(key, cancellationToken);
                }
                // Levels the matrix already announced, for the open tickets that are due above their level.
                var due = candidates
                    .Where(c => !TicketEscalationState.IsResolvedStatus(c.Status) && NeedsChange(c, matrices[TicketEscalationService.KeyOf(c.OrganizationId)].Matrix, now))
                    .Select(c => c.Id).ToList();
                announced = await new TicketEscalationService(db, _clock).MatrixAnnouncedLevelsAsync(due, cancellationToken);
            }
            afterCreatedAt = candidates[^1].CreatedAt;
            afterId = candidates[^1].Id;
            evaluated += candidates.Count;

            foreach (var candidate in candidates)
            {
                var matrix = matrices[TicketEscalationService.KeyOf(candidate.OrganizationId)];
                var levels = announced.GetValueOrDefault(candidate.Id) ?? NoLevels;
                if (!NeedsChange(candidate, matrix.Matrix, now, levels)) continue;

                // A long round outlives its lease: renew it, and stop when another instance took over.
                if (_clock.GetUtcNow() - leaseRenewedAt >= _options.LeaseDuration / 3)
                {
                    leaseRenewedAt = _clock.GetUtcNow();
                    if (!await TryClaimLeaseAsync(leaseRenewedAt, cancellationToken))
                    {
                        stillLeader = false;
                        _logger.LogWarning("Escalation round stopped after {Evaluated} tickets: the lease was taken over", evaluated);
                        break;
                    }
                }

                var result = await ApplyAsync(candidate.Id, matrix.Matrix, matrix.Version, cancellationToken);
                if (result.Ticket == null) continue;
                if (result.Action == TicketEscalationActions.Closed) closed++;
                else escalated++;
                changed.Add(result.Ticket);
            }
            if (candidates.Count < pageSize) break;

            if (stillLeader && _clock.GetUtcNow() - leaseRenewedAt >= _options.LeaseDuration / 3)
            {
                leaseRenewedAt = _clock.GetUtcNow();
                stillLeader = await TryClaimLeaseAsync(leaseRenewedAt, cancellationToken);
            }
        }

        if (stillLeader) await RecordRoundAsync(now, escalated, closed, cancellationToken);
        if (changed.Count > 0) await AnnounceAsync(changed);
        if (escalated + closed > 0)
        {
            _logger.LogInformation("Escalation round: {Escalated} raised, {Closed} closed of {Evaluated} tickets", escalated, closed, evaluated);
        }
        return new EscalationRoundResult(stillLeader, evaluated, escalated, closed);
    }

    private static readonly IReadOnlySet<int> NoLevels = new HashSet<int>();

    /// <summary>The cheap, read-only check whether <see cref="TicketEscalationService.ApplyMatrixAsync"/> would change the ticket.</summary>
    /// <param name="announcedLevels">Levels the matrix already raised the ticket to; null = not known yet (assume none).</param>
    public static bool NeedsChange(MaintenanceTicket ticket, EscalationMatrixDefinition matrix, DateTimeOffset now, IReadOnlySet<int>? announcedLevels = null)
    {
        if (TicketEscalationState.IsResolvedStatus(ticket.Status)) return ticket.IsEscalated;
        if (matrix.SuspendWhilePending && TicketEscalationState.IsPendingStatus(ticket.Status)) return false;
        var ladder = EscalationMatrixEvaluator.Evaluate(matrix, ticket.Priority, ticket.IsLineStop, ticket.CreatedAt, now);
        if (ladder.DueLevel <= ticket.EscalationLevel) return false;
        return announcedLevels == null || TicketEscalationService.NextMatrixStep(ladder, ticket.EscalationLevel, announcedLevels) != null;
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
            // Another writer got there first (unique ticket/level matrix event, or the ticket changed): next round
            // decides again. A level the matrix announced before is skipped up front, so this is a real race.
            _logger.LogInformation(ex, "Escalation of ticket {TicketId} not saved (written concurrently); retried next round", ticketId);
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
