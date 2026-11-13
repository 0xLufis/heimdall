using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace App.Backend.Api.Services.TelemetryHistory;

/// <summary>Minute buckets not yet written to the database (read by the trend queries).</summary>
public interface IPendingTelemetryHistory
{
    /// <summary>Unflushed buckets of one station (optionally one metric), copies.</summary>
    IReadOnlyList<StationTelemetryMinute> Pending(Guid machineId, string? metric = null);
}
