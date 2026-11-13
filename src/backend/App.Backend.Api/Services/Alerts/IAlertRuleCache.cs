using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace App.Backend.Api.Services.Alerts;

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
