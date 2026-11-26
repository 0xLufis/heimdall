namespace Heimdall.Agent.Daemon.Extensions;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Extensions;
using Heimdall.Contracts.Sanitization;
using Microsoft.Extensions.Logging;

public class ExtensionRegistry : IExtensionRegistry
{
    private record RegisteredEntry(CustomComponentSubmission Submission, DateTimeOffset ExpiresAt, long MonotonicExpiryTimestamp);

    /// <summary>Metric points kept for forwarding; beyond it (or <see cref="MaxQueuedTelemetryBytes"/>) the oldest are dropped.</summary>
    public const int MaxQueuedPoints = 10_000;
    public const long MaxQueuedTelemetryBytes = 4L * 1024 * 1024;
    /// <summary>Events kept for forwarding; beyond it (or <see cref="MaxQueuedEventBytes"/>) the oldest are dropped.</summary>
    public const int MaxQueuedEvents = 1_000;
    public const long MaxQueuedEventBytes = 4L * 1024 * 1024;
    /// <summary>Longest metric key and event message accepted.</summary>
    public const int MaxKeyLength = 200;
    public const int MaxMessageLength = 4_000;
    /// <summary>Largest event payload (JSON characters); a Lua plugin's payload is counted before it is serialised.</summary>
    public const int MaxPayloadChars = 64 * 1024;
    public static readonly IReadOnlyList<string> EventLevels = new[] { "Info", "Warning", "High", "Critical" };

    private readonly IConfigurationService _configService;
    private readonly ILogger<ExtensionRegistry> _logger;
    private readonly ConcurrentDictionary<string, RegisteredEntry> _components = new(StringComparer.OrdinalIgnoreCase);
    private readonly BoundedQueue<ExtensionMetricPoint> _telemetryQueue = new(MaxQueuedPoints, MaxQueuedTelemetryBytes, p => p.EstimatedBytes);
    private readonly BoundedQueue<ExtensionEvent> _eventQueue = new(MaxQueuedEvents, MaxQueuedEventBytes, e => e.EstimatedBytes);
    private readonly SemaphoreSlim _pending = new(0, 1);

    public ExtensionRegistry(IConfigurationService configService, ILogger<ExtensionRegistry> logger)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public bool RegisterOrUpdateComponent(CustomComponentSubmission submission, out string? error)
    {
        error = null;
        if (submission == null)
        {
            error = "Submission cannot be null.";
            _logger.LogWarning("Component registration rejected: submission payload is null.");
            return false;
        }

        if (string.IsNullOrWhiteSpace(submission.ComponentName))
        {
            error = "ComponentName is required.";
            _logger.LogWarning("Component registration rejected: ComponentName is required.");
            return false;
        }

        // Sanitize component name to safe token
        string safeName = StringSanitizer.ToSafeToken(submission.ComponentName);
        submission.ComponentName = safeName;
        submission.Technology = StringSanitizer.ToSafeToken(submission.Technology, fallback: "CustomPlugin");
        submission.ComponentType = StringSanitizer.ToSafeToken(submission.ComponentType, fallback: "sensor");

        if (!string.IsNullOrEmpty(submission.ParentComponentName))
        {
            submission.ParentComponentName = StringSanitizer.StripCrlf(submission.ParentComponentName);
        }

        // Serialize Data if DataJson not provided
        if (string.IsNullOrEmpty(submission.DataJson) && submission.Data != null)
        {
            try
            {
                submission.DataJson = JsonSerializer.Serialize(submission.Data);
            }
            catch (Exception ex)
            {
                error = $"Failed to serialize component data: {ex.Message}";
                _logger.LogWarning(ex, "Component registration rejected for '{ComponentName}': data serialization failure.", safeName);
                return false;
            }
        }

        // Enforce maximum payload size
        int maxBytes = _configService.Config.ExtensionPayloadMaxBytes;
        if (!string.IsNullOrEmpty(submission.DataJson) && submission.DataJson.Length > maxBytes)
        {
            error = $"Payload size ({submission.DataJson.Length} bytes) exceeds configured limit ({maxBytes} bytes).";
            _logger.LogWarning("Component registration rejected for '{ComponentName}': payload size {Size} exceeds limit {Limit}.", safeName, submission.DataJson.Length, maxBytes);
            return false;
        }

        // Monotonic timer guarding against system clock manipulation / time drift
        int ttlSeconds = submission.TtlSeconds ?? _configService.Config.DefaultExtensionTtlSeconds;
        var expiresAt = DateTimeOffset.UtcNow.AddSeconds(ttlSeconds);
        long monotonicExpiry = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(ttlSeconds * (double)System.Diagnostics.Stopwatch.Frequency);

        var entry = new RegisteredEntry(submission, expiresAt, monotonicExpiry);
        _components[safeName] = entry;

        _logger.LogInformation("Registered custom component '{ComponentName}' (Type: {Type}, Technology: {Tech}, TTL: {Ttl}s)",
            safeName, submission.ComponentType, submission.Technology, ttlSeconds);

        return true;
    }

    public bool RemoveComponent(string componentName)
    {
        string safeName = StringSanitizer.ToSafeToken(componentName);
        bool removed = _components.TryRemove(safeName, out _);
        if (removed)
        {
            _logger.LogInformation("Removed custom component '{ComponentName}'", safeName);
        }
        return removed;
    }

    public IReadOnlyList<CustomComponentSubmission> GetActiveComponents()
    {
        var nowUtc = DateTimeOffset.UtcNow;
        long nowTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        var active = new List<CustomComponentSubmission>();

        foreach (var kvp in _components)
        {
            // Verify expiry against both UTC clock and monotonic hardware timestamp
            if (nowUtc < kvp.Value.ExpiresAt && nowTimestamp < kvp.Value.MonotonicExpiryTimestamp)
            {
                active.Add(kvp.Value.Submission);
            }
            else
            {
                // Expired: prune lazily
                _components.TryRemove(kvp.Key, out _);
            }
        }

        return active;
    }

    public bool EnqueueTelemetry(CustomTelemetrySubmission telemetry, out string? error)
    {
        error = null;
        if (telemetry?.Metrics == null || telemetry.Metrics.Count == 0)
        {
            error = "Telemetry submission must contain at least one metric point.";
            return false;
        }
        string source = SourceToken(telemetry.Source);
        var now = DateTimeOffset.UtcNow;
        var points = new List<ExtensionMetricPoint>(telemetry.Metrics.Count);
        foreach (var metric in telemetry.Metrics)
        {
            string key = metric?.Key?.Trim() ?? string.Empty;
            if (key.Length == 0 || key.Length > MaxKeyLength || key.Any(char.IsControl))
            {
                error = $"Every metric needs a key of 1 to {MaxKeyLength} characters without control characters.";
                return false;
            }
            if (!double.IsFinite(metric!.Value))
            {
                error = $"Metric '{key}' has no finite value.";
                return false;
            }
            string? unit = NormalizeUnit(metric.Unit);
            points.Add(new ExtensionMetricPoint(source, key, metric.Value, metric.Timestamp ?? now, unit));
        }

        foreach (var point in points) _telemetryQueue.Enqueue(point);
        Signal();
        return true;
    }

    /// <summary>Longest metric unit kept (characters).</summary>
    public const int MaxUnitLength = 32;

    /// <summary>A metric unit as it is queued and kept: line breaks removed, cut to <see cref="MaxUnitLength"/>; null when blank.</summary>
    public static string? NormalizeUnit(string? unit)
    {
        if (string.IsNullOrWhiteSpace(unit)) return null;
        // Cut first so a megabyte-long unit is not copied whole by the sanitiser.
        string cut = unit.Length > MaxUnitLength * 4 ? unit[..(MaxUnitLength * 4)] : unit;
        string clean = StringSanitizer.StripCrlf(cut);
        if (clean.Length == 0) return null;
        return clean.Length > MaxUnitLength ? StringSanitizer.Truncate(clean, MaxUnitLength) : clean;
    }

    public bool EnqueueEvent(CustomEventSubmission customEvent, out string? error)
    {
        error = null;
        string message = customEvent?.Message?.Trim() ?? string.Empty;
        if (message.Length == 0)
        {
            error = "Event message is required.";
            return false;
        }
        if (message.Length > MaxMessageLength)
        {
            error = $"Event message is longer than {MaxMessageLength} characters.";
            return false;
        }
        string level = EventLevels.FirstOrDefault(l => string.Equals(l, customEvent!.Level?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? string.Empty;
        if (level.Length == 0)
        {
            error = $"Event level must be one of {string.Join(", ", EventLevels)}.";
            return false;
        }
        string? payloadJson = null;
        if (customEvent!.Payload != null)
        {
            try { payloadJson = JsonSerializer.Serialize(customEvent.Payload); }
            catch (Exception ex) when (ex is NotSupportedException or JsonException)
            {
                error = $"The event payload cannot be serialized: {ex.Message}";
                return false;
            }
            if (payloadJson.Length > MaxPayloadChars)
            {
                error = $"The event payload is longer than {MaxPayloadChars} characters.";
                return false;
            }
        }
        var timestamp = customEvent.Timestamp == default ? DateTimeOffset.UtcNow : customEvent.Timestamp;
        _eventQueue.Enqueue(new ExtensionEvent(SourceToken(customEvent.Source), level, StringSanitizer.StripCrlf(message), payloadJson, timestamp));
        Signal();
        return true;
    }

    public IReadOnlyList<ExtensionMetricPoint> TakeTelemetry(int max) => _telemetryQueue.Take(max);

    public void ReturnTelemetry(IReadOnlyList<ExtensionMetricPoint> points) => _telemetryQueue.ReturnToFront(points);

    public IReadOnlyList<ExtensionEvent> TakeEvents(int max) => _eventQueue.Take(max);

    public void ReturnEvents(IReadOnlyList<ExtensionEvent> events) => _eventQueue.ReturnToFront(events);

    public ExtensionQueueCounters Counters => new(_telemetryQueue.Count, _telemetryQueue.Dropped, _eventQueue.Count, _eventQueue.Dropped);

    public async Task<bool> WaitForQueuedAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        await _pending.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);

    private void Signal()
    {
        try { _pending.Release(); }
        catch (SemaphoreFullException) { /* a wake-up is already pending */ }
    }

    /// <summary>The submitter's source as a token (letters, digits, '.', '_', '-'), at most 48 characters.</summary>
    private static string SourceToken(string? source)
    {
        string token = StringSanitizer.ToSafeToken(source, fallback: "Custom");
        return StringSanitizer.Truncate(token, 48);
    }
}

/// <summary>One metric of an extension telemetry submission, waiting to be forwarded.</summary>
public sealed record ExtensionMetricPoint(string Source, string Key, double Value, DateTimeOffset Timestamp, string? Unit = null)
{
    internal int EstimatedBytes => 64 + 2 * (Source.Length + Key.Length + (Unit?.Length ?? 0));
}

/// <summary>An extension event waiting to be forwarded.</summary>
public sealed record ExtensionEvent(string Source, string Level, string Message, string? PayloadJson, DateTimeOffset Timestamp)
{
    internal int EstimatedBytes => 96 + 2 * (Source.Length + Level.Length + Message.Length + (PayloadJson?.Length ?? 0));
}

/// <summary>What waits to be forwarded and what was dropped (oldest first) because the queues were full.</summary>
public sealed record ExtensionQueueCounters(int QueuedPoints, long DroppedPoints, int QueuedEvents, long DroppedEvents);

/// <summary>
/// A FIFO bounded by item count and estimated bytes: an item that does not fit pushes the oldest out (counted in
/// <see cref="Dropped"/>). Items taken for a send that failed go back to the front, as far as they fit.
/// </summary>
internal sealed class BoundedQueue<T>
{
    private readonly LinkedList<T> _items = new();
    private readonly object _gate = new();
    private readonly int _maxItems;
    private readonly long _maxBytes;
    private readonly Func<T, int> _sizeOf;
    private long _bytes;
    private long _dropped;

    public BoundedQueue(int maxItems, long maxBytes, Func<T, int> sizeOf)
    {
        _maxItems = maxItems;
        _maxBytes = maxBytes;
        _sizeOf = sizeOf;
    }

    public int Count { get { lock (_gate) return _items.Count; } }
    public long Dropped { get { lock (_gate) return _dropped; } }

    public void Enqueue(T item)
    {
        lock (_gate)
        {
            _items.AddLast(item);
            _bytes += _sizeOf(item);
            while (_items.Count > _maxItems || (_bytes > _maxBytes && _items.Count > 0))
            {
                _bytes -= _sizeOf(_items.First!.Value);
                _items.RemoveFirst();
                _dropped++;
            }
        }
    }

    public IReadOnlyList<T> Take(int max)
    {
        var taken = new List<T>();
        lock (_gate)
        {
            while (taken.Count < max && _items.First is { } first)
            {
                _items.RemoveFirst();
                _bytes -= _sizeOf(first.Value);
                taken.Add(first.Value);
            }
        }
        return taken;
    }

    /// <summary>Puts <paramref name="items"/> (taken earlier, oldest first) back in front of what arrived since; what no longer fits is dropped.</summary>
    public void ReturnToFront(IReadOnlyList<T> items)
    {
        lock (_gate)
        {
            for (int i = items.Count - 1; i >= 0; i--)
            {
                int size = _sizeOf(items[i]);
                if (_items.Count >= _maxItems || _bytes + size > _maxBytes)
                {
                    // The queue filled up meanwhile: these are older than everything in it.
                    _dropped += i + 1;
                    return;
                }
                _items.AddFirst(items[i]);
                _bytes += size;
            }
        }
    }
}
