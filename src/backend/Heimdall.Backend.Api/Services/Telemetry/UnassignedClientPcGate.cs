namespace Heimdall.Backend.Api.Services.Telemetry;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>Limits on client PCs created automatically for devices nobody registered (section <c>Ingestion:AutoRegistration</c>).</summary>
public sealed class DeviceAutoRegistrationOptions
{
    public const string SectionName = "Ingestion:AutoRegistration";

    /// <summary>Client PCs created from unknown devices per minute (process-wide). 0 disables automatic creation.</summary>
    public int MaxPerMinute { get; set; } = 30;

    /// <summary>Client PCs without an organisation that may exist at once; beyond it unknown devices are refused until an administrator assigns or deletes some.</summary>
    public int MaxUnassigned { get; set; } = 500;
}

/// <summary>
/// Admits the automatic creation of an organisation-less client PC for a device that reported without being
/// registered. Bounds the rate (sliding minute) and the number of unassigned PCs, so an agent-key holder
/// cannot flood the inventory with invented machine identifiers; refusals are logged at most once a minute.
/// </summary>
public sealed class UnassignedClientPcGate
{
    private readonly DeviceAutoRegistrationOptions _options;
    private readonly ILogger<UnassignedClientPcGate> _logger;
    private readonly TimeProvider _clock;
    private readonly Queue<DateTimeOffset> _recent = new();
    private readonly Lock _lock = new();
    private DateTimeOffset _lastRefusalLog = DateTimeOffset.MinValue;
    private long _refused;

    public UnassignedClientPcGate(DeviceAutoRegistrationOptions options, ILogger<UnassignedClientPcGate> logger, TimeProvider? clock = null)
    {
        _options = options;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Automatic creations refused since start.</summary>
    public long Refused => Interlocked.Read(ref _refused);

    /// <summary>
    /// True when a client PC may be created for <paramref name="machineIdentifier"/> now (the slot is then
    /// taken). <paramref name="db"/> counts the existing unassigned PCs (unscoped).
    /// </summary>
    public async Task<bool> TryAdmitAsync(AppDbContext db, string machineIdentifier, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        lock (_lock)
        {
            while (_recent.Count > 0 && now - _recent.Peek() >= TimeSpan.FromMinutes(1)) _recent.Dequeue();
            if (_recent.Count >= _options.MaxPerMinute)
            {
                return Refuse(machineIdentifier, $"more than {_options.MaxPerMinute} new devices per minute", now);
            }
        }

        var unassigned = await db.ClientPcs.IgnoreQueryFilters().CountAsync(p => p.OrganizationId == null, cancellationToken);
        if (unassigned >= _options.MaxUnassigned)
        {
            lock (_lock) return Refuse(machineIdentifier, $"{unassigned} client PCs without an organisation already exist (limit {_options.MaxUnassigned})", now);
        }

        lock (_lock)
        {
            if (_recent.Count >= _options.MaxPerMinute)
            {
                return Refuse(machineIdentifier, $"more than {_options.MaxPerMinute} new devices per minute", now);
            }
            _recent.Enqueue(now);
        }
        _logger.LogInformation("Registering unknown device {MachineIdentifier} as a client PC without an organisation (assign it to an organisation)", machineIdentifier);
        return true;
    }

    /// <summary>
    /// Gives back the slot of an admission whose client PC could not be created (the insert failed, e.g. a concurrent
    /// registration took its identifier), so failing inserts do not use up the minute's budget for other devices.
    /// </summary>
    public void ReleaseAdmission()
    {
        lock (_lock)
        {
            if (_recent.Count == 0) return;
            // The queue is in admission order: drop the newest entry.
            var kept = _recent.ToArray()[..^1];
            _recent.Clear();
            foreach (var admittedAt in kept) _recent.Enqueue(admittedAt);
        }
    }

    private bool Refuse(string machineIdentifier, string reason, DateTimeOffset now)
    {
        Interlocked.Increment(ref _refused);
        if (now - _lastRefusalLog >= TimeSpan.FromMinutes(1))
        {
            _lastRefusalLog = now;
            _logger.LogWarning("Not registering unknown device {MachineIdentifier}: {Reason} ({Refused} refused since start). " +
                               "Register the device or raise Ingestion:AutoRegistration limits.", machineIdentifier, reason, Refused);
        }
        return false;
    }
}
