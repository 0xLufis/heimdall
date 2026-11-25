namespace Heimdall.Backend.Api.Services.Alerts;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Periodically evaluates the rules that no single sample can decide:
/// <see cref="AlertConditionType.TelemetryStale"/> (a station that reported before went silent) and
/// <see cref="AlertConditionType.OpenTickets"/> (open tickets per station, one grouped query).
/// Raised alerts go through <see cref="IAlertDispatcher"/> (cooldown, persistence, SignalR).
/// </summary>
public sealed class AlertSweepService : BackgroundService
{
    /// <summary>Time between two sweeps.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IAlertRuleCache _rules;
    private readonly IAlertDispatcher _dispatcher;
    private readonly IStationFreshnessTracker _freshness;
    private readonly IStationFreshnessView? _freshnessView;
    private readonly ICacheService? _cache;
    private readonly TimeProvider _clock;
    private readonly ILogger<AlertSweepService> _logger;

    public AlertSweepService(
        IServiceScopeFactory scopeFactory,
        IAlertRuleCache rules,
        IAlertDispatcher dispatcher,
        ILogger<AlertSweepService> logger,
        ICacheService? cache = null,
        IStationFreshnessTracker? freshness = null,
        TimeProvider? clock = null,
        IStationFreshnessView? freshnessView = null)
    {
        _freshnessView = freshnessView;
        _scopeFactory = scopeFactory;
        _rules = rules;
        _dispatcher = dispatcher;
        _logger = logger;
        _cache = cache;
        _freshness = freshness ?? StationFreshnessTracker.Shared;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Alert sweep failed");
            }
        }
    }

    /// <summary>One sweep; returns the number of alerts raised.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        var rules = (await _rules.GetEnabledRulesAsync(cancellationToken))
            .Where(r => r.ConditionType is AlertConditionType.TelemetryStale or AlertConditionType.OpenTickets)
            .ToList();
        if (rules.Count == 0) return 0;

        var now = _clock.GetUtcNow();
        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        var machines = await db.Machines.AsNoTracking().IgnoreQueryFilters()
            .Select(m => new { m.Id, m.OrganizationId, m.Name, m.Status })
            .ToListAsync(cancellationToken);
        machines = machines.Where(m => !IsRetired(m.Status)).ToList();

        int raised = 0;
        var staleRules = rules.Where(r => r.ConditionType == AlertConditionType.TelemetryStale).ToList();
        if (staleRules.Count > 0)
        {
            foreach (var machine in machines.Where(m => staleRules.Any(r => AlertRuleLogic.Covers(r, m.Id, m.OrganizationId))))
            {
                var lastData = await LastDataAtAsync(machine.Id);
                if (lastData == null) continue; // never reported: not instrumented, not stale
                var silence = now - lastData.Value;
                foreach (var rule in staleRules.Where(r => AlertRuleLogic.Covers(r, machine.Id, machine.OrganizationId)))
                {
                    if (silence.TotalSeconds < rule.StaleAfterSeconds) continue;
                    if (await _dispatcher.RaiseAsync(new AlertCandidate(rule, machine.Id, machine.OrganizationId,
                            $"{rule.Name}: {machine.Name} sent no telemetry for {silence.TotalSeconds:0} s (limit {rule.StaleAfterSeconds} s)",
                            Math.Round(silence.TotalSeconds), rule.StaleAfterSeconds, now), cancellationToken) != null)
                    {
                        raised++;
                    }
                }
            }
        }

        var ticketRules = rules.Where(r => r.ConditionType == AlertConditionType.OpenTickets).ToList();
        if (ticketRules.Count > 0)
        {
            var open = await db.MaintenanceTickets.AsNoTracking().IgnoreQueryFilters()
                .Where(t => t.MachineId != null && t.Status != "Resolved" && t.Status != "Closed")
                .Select(t => new { MachineId = t.MachineId!.Value, t.Priority })
                .ToListAsync(cancellationToken);
            var byMachine = open.GroupBy(t => t.MachineId).ToDictionary(g => g.Key, g => g.Select(t => t.Priority).ToList());
            foreach (var machine in machines.Where(m => byMachine.ContainsKey(m.Id)))
            {
                foreach (var rule in ticketRules.Where(r => AlertRuleLogic.Covers(r, machine.Id, machine.OrganizationId)))
                {
                    var count = byMachine[machine.Id].Count(p => rule.TicketPriority == null || string.Equals(p, rule.TicketPriority, StringComparison.OrdinalIgnoreCase));
                    if (count < rule.OpenTicketThreshold) continue;
                    if (await _dispatcher.RaiseAsync(new AlertCandidate(rule, machine.Id, machine.OrganizationId,
                            $"{rule.Name}: {machine.Name} has {count} open {(rule.TicketPriority == null ? string.Empty : rule.TicketPriority + " ")}tickets (limit {rule.OpenTicketThreshold})",
                            count, rule.OpenTicketThreshold, now), cancellationToken) != null)
                    {
                        raised++;
                    }
                }
            }
        }
        return raised;
    }

    private async Task<DateTimeOffset?> LastDataAtAsync(Guid machineId)
    {
        DateTimeOffset? snapshotAt = null;
        if (_cache != null)
        {
            try
            {
                snapshotAt = (await _cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machineId)))?.LastTelemetryAt;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Snapshot read failed for {Machine}", machineId);
            }
        }
        var arrivals = _freshnessView != null ? await _freshnessView.GetAsync(machineId) : _freshness.Get(machineId);
        return StationFreshnessPolicy.Latest(snapshotAt, arrivals?.LastArrivalAt);
    }

    private static bool IsRetired(string? status) =>
        status != null && (status.Equals("decommissioned", StringComparison.OrdinalIgnoreCase) || status.Equals("dismantled", StringComparison.OrdinalIgnoreCase));
}
