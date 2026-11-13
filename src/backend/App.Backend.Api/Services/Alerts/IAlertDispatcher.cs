using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using App.Backend.Api.Hubs;
using App.Contracts.Telemetry;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace App.Backend.Api.Services.Alerts;

/// <summary>Raises alerts: cooldown per rule and station, persistence (<c>alert_events</c>) and SignalR <c>AlertRaised</c>.</summary>
public interface IAlertDispatcher
{
    /// <summary>The stored alert, or null when the rule is cooling down for that station.</summary>
    Task<AlertEvent?> RaiseAsync(AlertCandidate candidate, CancellationToken cancellationToken = default);
}
