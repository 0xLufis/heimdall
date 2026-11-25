using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Heimdall.Backend.Api.Security.RateLimiting;

/// <summary>
/// Per-reporter limits on the ingestion paths where the reporter is only known inside the request or message: the
/// device of an MQTT topic, the machine identifier of a crash report, the workstation of a kiosk ticket, the station
/// of a machine-raised ticket. A misbehaving reporter is cut off (and reported to <see cref="RateLimitMonitor"/>)
/// without affecting the others. Limits: <see cref="HeimdallRateLimitOptions.Reporters"/>.
/// </summary>
public sealed class ReporterThrottle : IDisposable
{
    private readonly IOptions<HeimdallRateLimitOptions> _options;
    private readonly RateLimitMonitor _monitor;
    private readonly PartitionedRateLimiter<(string Category, string Reporter)> _limiter;

    public ReporterThrottle(IOptions<HeimdallRateLimitOptions> options, RateLimitMonitor monitor)
    {
        _options = options;
        _monitor = monitor;
        _limiter = PartitionedRateLimiter.Create<(string Category, string Reporter), (string, string)>(key =>
        {
            var (permits, window) = _options.Value.Reporters.For(key.Category).Effective();
            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true
            });
        });
    }

    /// <summary>
    /// Takes one permit of <paramref name="reporter"/> in <paramref name="category"/>
    /// (<see cref="ReporterCategories"/>). False: over the limit; <paramref name="retryAfter"/> is when the window ends.
    /// </summary>
    public bool TryAcquire(string category, string? reporter, out TimeSpan retryAfter)
    {
        retryAfter = TimeSpan.Zero;
        if (!_options.Value.Enabled) return true;
        var key = (category, string.IsNullOrWhiteSpace(reporter) ? "(unnamed)" : Clip(reporter.Trim()));
        using var lease = _limiter.AttemptAcquire(key);
        if (lease.IsAcquired) return true;

        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var after) && after > TimeSpan.Zero
            ? after
            : _options.Value.Reporters.For(category).Effective().Window;
        _monitor.Rejected(category, key.Item2);
        return false;
    }

    private static string Clip(string reporter) => Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(reporter, 128);

    public void Dispose() => _limiter.Dispose();
}
