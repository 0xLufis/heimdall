namespace Heimdall.Backend.Api.Services.Alerts;

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Telemetry;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>A rule that matched for a station, before dedup.</summary>
public sealed record AlertCandidate(AlertRule Rule, Guid MachineId, string? OrganizationId, string Message, double? ObservedValue, double? Threshold, DateTimeOffset At);

/// <inheritdoc cref="IAlertDispatcher"/>
/// <remarks>
/// Dedup: an in-memory "last raised" map per rule and station answers the common case without I/O.
/// When this instance has no entry (first alert after a start, or another instance raised it), the
/// newest stored alert of the pair is checked, so restarts and several instances do not repeat an
/// alert inside its cooldown (two instances racing on the same first sample can still both raise once).
/// </remarks>
public sealed class AlertDispatcher : IAlertDispatcher
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly ILogger<AlertDispatcher> _logger;
    private readonly ConcurrentDictionary<(Guid Rule, Guid Machine), DateTimeOffset> _lastRaised = new();

    public AlertDispatcher(IServiceScopeFactory scopeFactory, ILogger<AlertDispatcher> logger, IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _hub = hub;
    }

    public async Task<AlertEvent?> RaiseAsync(AlertCandidate candidate, CancellationToken cancellationToken = default)
    {
        var key = (candidate.Rule.Id, candidate.MachineId);
        var cooldown = TimeSpan.FromSeconds(Math.Clamp(candidate.Rule.CooldownSeconds, AlertRule.MinCooldownSeconds, AlertRule.MaxCooldownSeconds));
        if (_lastRaised.TryGetValue(key, out var last) && candidate.At - last < cooldown) return null;

        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        if (last == default)
        {
            var stored = await db.AlertEvents.AsNoTracking().IgnoreQueryFilters()
                .Where(e => e.RuleId == candidate.Rule.Id && e.MachineId == candidate.MachineId)
                .OrderByDescending(e => e.TriggeredAt)
                .Select(e => (DateTimeOffset?)e.TriggeredAt)
                .FirstOrDefaultAsync(cancellationToken);
            if (stored is { } storedAt && candidate.At - storedAt < cooldown)
            {
                _lastRaised[key] = storedAt;
                return null;
            }
        }

        // Claim the slot before the write so parallel samples of this station raise once.
        if (!TryClaim(key, last, candidate.At)) return null;

        var alert = new AlertEvent
        {
            Id = Guid.NewGuid(),
            RuleId = candidate.Rule.Id,
            RuleName = candidate.Rule.Name,
            OrganizationId = candidate.OrganizationId,
            MachineId = candidate.MachineId,
            ConditionType = candidate.Rule.ConditionType,
            Severity = candidate.Rule.Severity,
            Message = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(candidate.Message, 500),
            ObservedValue = candidate.ObservedValue,
            Threshold = candidate.Threshold,
            TriggeredAt = candidate.At
        };
        db.AlertEvents.Add(alert);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            // Give the slot back: a claim left behind would suppress this alert for its whole cooldown (up to 7 days)
            // although nothing was stored. Only this claim is undone, not one a parallel sample made since.
            if (last == default) _lastRaised.TryRemove(new(key, candidate.At));
            else _lastRaised.TryUpdate(key, last, candidate.At);
            throw;
        }
        _logger.LogInformation("Alert {Rule} raised for station {Machine}: {Message}", candidate.Rule.Name, candidate.MachineId, alert.Message);

        if (_hub != null)
        {
            try
            {
                await MaintenanceHubGroups.ForOrganization(_hub.Clients, alert.OrganizationId).AlertRaised(ToBroadcast(alert));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to broadcast alert {Alert}", alert.Id);
            }
        }
        return alert;
    }

    private bool TryClaim((Guid, Guid) key, DateTimeOffset expected, DateTimeOffset at) =>
        expected == default ? _lastRaised.TryAdd(key, at) : _lastRaised.TryUpdate(key, at, expected);

    public static AlertRaisedBroadcastDto ToBroadcast(AlertEvent alert) => new()
    {
        AlertId = alert.Id,
        RuleId = alert.RuleId,
        RuleName = alert.RuleName,
        StationId = alert.MachineId.ToString(),
        OrganizationId = alert.OrganizationId,
        ConditionType = alert.ConditionType.ToString(),
        Severity = alert.Severity.ToString(),
        Message = alert.Message,
        ObservedValue = alert.ObservedValue,
        Threshold = alert.Threshold,
        TriggeredAt = alert.TriggeredAt
    };
}
