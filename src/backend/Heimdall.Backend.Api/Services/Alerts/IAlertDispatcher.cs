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

namespace Heimdall.Backend.Api.Services.Alerts;

/// <summary>Raises alerts: cooldown per rule and station, persistence (<c>alert_events</c>) and SignalR <c>AlertRaised</c>.</summary>
public interface IAlertDispatcher
{
    /// <summary>The stored alert, or null when the rule is cooling down for that station.</summary>
    Task<AlertEvent?> RaiseAsync(AlertCandidate candidate, CancellationToken cancellationToken = default);
}
