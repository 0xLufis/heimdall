using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Options;

namespace Heimdall.Backend.Api.Security.RateLimiting;

/// <summary>A caller or reporter that was throttled recently.</summary>
public sealed record ThrottledReporter(string Scope, string Reporter, long Rejected, DateTimeOffset FirstRejectedAt, DateTimeOffset LastRejectedAt);

/// <summary>
/// Records what the rate limits rejected: a metric (<c>heimdall.rate_limit.rejections</c>, tagged with the scope),
/// one log line per throttled caller or reporter and then a summary at most every
/// <see cref="HeimdallRateLimitOptions.LogIntervalSeconds"/>, and the list of who is being throttled for
/// <c>GET api/v1/admin/rate-limits</c>.
/// </summary>
public sealed class RateLimitMonitor : IDisposable
{
    public const string MeterName = "Heimdall.RateLimiting";

    /// <summary>How long a throttled reporter stays listed after its last rejection.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromMinutes(15);

    private const int MaxEntries = 5000;

    private sealed class Entry
    {
        public long Rejected;
        public long SinceLastLog;
        public DateTimeOffset First;
        public DateTimeOffset Last;
        public DateTimeOffset LastLogged;
    }

    private readonly ConcurrentDictionary<(string Scope, string Reporter), Entry> _entries = new();
    private readonly ConcurrentDictionary<string, long> _totals = new(StringComparer.Ordinal);
    private readonly ILogger<RateLimitMonitor> _logger;
    private readonly IOptions<HeimdallRateLimitOptions> _options;
    private readonly TimeProvider _clock;
    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _rejections;

    public RateLimitMonitor(ILogger<RateLimitMonitor> logger, IOptions<HeimdallRateLimitOptions> options, TimeProvider? clock = null)
    {
        _logger = logger;
        _options = options;
        _clock = clock ?? TimeProvider.System;
        _rejections = _meter.CreateCounter<long>("heimdall.rate_limit.rejections", description: "Requests and messages rejected by a rate limit.");
    }

    /// <summary>Counts one rejection of <paramref name="reporter"/> under <paramref name="scope"/> (a policy or reporter category).</summary>
    public void Rejected(string scope, string reporter)
    {
        _rejections.Add(1, new KeyValuePair<string, object?>("scope", scope));
        _totals.AddOrUpdate(scope, 1, static (_, n) => n + 1);

        var now = _clock.GetUtcNow();
        if (_entries.Count >= MaxEntries) Prune(now);
        var entry = _entries.GetOrAdd((scope, reporter), _ => new Entry { First = now });
        long summarised = -1;
        var first = false;
        lock (entry)
        {
            entry.Rejected++;
            entry.Last = now;
            if (entry.Rejected == 1)
            {
                first = true;
                entry.LastLogged = now;
            }
            else
            {
                entry.SinceLastLog++;
                if (now - entry.LastLogged >= TimeSpan.FromSeconds(Math.Max(1, _options.Value.LogIntervalSeconds)))
                {
                    summarised = entry.SinceLastLog;
                    entry.SinceLastLog = 0;
                    entry.LastLogged = now;
                }
            }
        }

        if (first)
        {
            _logger.LogWarning("Rate limit {Scope}: throttling {Reporter}; further rejections are counted and summarised at most every {Interval} s",
                scope, reporter, _options.Value.LogIntervalSeconds);
        }
        else if (summarised > 0)
        {
            _logger.LogWarning("Rate limit {Scope}: {Reporter} still throttled, {Count} more rejected", scope, reporter, summarised);
        }
    }

    /// <summary>Rejections under <paramref name="scope"/> since start.</summary>
    public long Total(string scope) => _totals.TryGetValue(scope, out var n) ? n : 0;

    /// <summary>Who was throttled within <see cref="Retention"/>, most recent first.</summary>
    public IReadOnlyList<ThrottledReporter> Snapshot()
    {
        var now = _clock.GetUtcNow();
        var list = new List<ThrottledReporter>();
        foreach (var (key, entry) in _entries)
        {
            lock (entry)
            {
                if (now - entry.Last <= Retention) list.Add(new ThrottledReporter(key.Scope, key.Reporter, entry.Rejected, entry.First, entry.Last));
            }
        }
        return list.OrderByDescending(r => r.LastRejectedAt).ToList();
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var (key, entry) in _entries)
        {
            if (now - entry.Last > Retention) _entries.TryRemove(key, out _);
        }
        // Still full of live entries (an address-rotating flood): forget the oldest half rather than grow.
        if (_entries.Count >= MaxEntries)
        {
            foreach (var key in _entries.OrderBy(e => e.Value.Last).Take(MaxEntries / 2).Select(e => e.Key).ToList()) _entries.TryRemove(key, out _);
        }
    }

    public void Dispose() => _meter.Dispose();
}
