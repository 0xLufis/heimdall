namespace App.Backend.Api.Services.Alerts;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>The enabled alert rules, held in memory for the ingestion hot path.</summary>
public interface IAlertRuleCache
{
    /// <summary>
    /// Enabled rules (every organization). Completes synchronously while the snapshot is fresh;
    /// reloads at most once per <see cref="AlertRuleCache.RefreshInterval"/> (single flight).
    /// </summary>
    ValueTask<IReadOnlyList<AlertRule>> GetEnabledRulesAsync(CancellationToken cancellationToken = default);

    /// <summary>Drops the snapshot (after a rule was written on this instance); others reload within the refresh interval.</summary>
    void Invalidate();
}

/// <inheritdoc cref="IAlertRuleCache"/>
public sealed class AlertRuleCache : IAlertRuleCache
{
    /// <summary>How long another instance's rule changes can take to apply here.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(30);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _reload = new(1, 1);
    private volatile Snapshot? _snapshot;

    private sealed record Snapshot(IReadOnlyList<AlertRule> Rules, DateTimeOffset LoadedAt);

    public AlertRuleCache(IServiceScopeFactory scopeFactory, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _clock = clock ?? TimeProvider.System;
    }

    public ValueTask<IReadOnlyList<AlertRule>> GetEnabledRulesAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = _snapshot;
        if (snapshot != null && _clock.GetUtcNow() - snapshot.LoadedAt < RefreshInterval)
        {
            return ValueTask.FromResult(snapshot.Rules);
        }
        return new ValueTask<IReadOnlyList<AlertRule>>(ReloadAsync(cancellationToken));
    }

    public void Invalidate() => _snapshot = null;

    private async Task<IReadOnlyList<AlertRule>> ReloadAsync(CancellationToken cancellationToken)
    {
        await _reload.WaitAsync(cancellationToken);
        try
        {
            var current = _snapshot;
            if (current != null && _clock.GetUtcNow() - current.LoadedAt < RefreshInterval) return current.Rules;

            using var scope = _scopeFactory.CreateScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
            var rules = await db.AlertRules.AsNoTracking().IgnoreQueryFilters()
                .Where(r => r.IsEnabled)
                .ToListAsync(cancellationToken);
            _snapshot = new Snapshot(rules, _clock.GetUtcNow());
            return rules;
        }
        finally
        {
            _reload.Release();
        }
    }
}
