namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Connection loop shared by the drivers: <see cref="RunSessionAsync"/> opens one connection and
/// reads until the connection is lost (it returns or throws); the base class then marks every value
/// bad, waits with exponential back-off (1 s doubling to 60 s, +/- 20 % jitter; reset once a session
/// delivered a value and stayed connected for <see cref="MinHealthySession"/>) and tries again, until
/// the run is cancelled.
/// </summary>
public abstract class PlcDriverBase : IPlcDriver
{
    public static readonly TimeSpan MinBackoff = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long a session must stay connected (and deliver a good value) before the back-off starts
    /// over: a session that delivers once and then fails right away (a symbol that cannot be monitored,
    /// a range that times out) keeps backing off instead of reconnecting about once a second.
    /// </summary>
    public static readonly TimeSpan MinHealthySession = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<string, PlcPointSample> _values = new(StringComparer.Ordinal);
    private readonly object _healthLock = new();
    private readonly Func<int, TimeSpan> _backoff;
    private PlcConnectionState _state = PlcConnectionState.Stopped;
    private DateTimeOffset? _lastConnectedAt, _lastReadAt, _lastPublishedAt, _lastErrorAt;
    private long _readCount, _errorCount, _reconnectCount, _publishCount;
    private string? _lastError;
    private string? _detail;
    private bool _deliveredThisSession;
    private long? _sessionConnectedAt;

    protected PlcDriverBase(PlcDriverConfig config, ILogger logger, TimeProvider? timeProvider = null, Func<int, TimeSpan>? backoff = null)
    {
        Config = config ?? throw new ArgumentNullException(nameof(config));
        Logger = logger ?? throw new ArgumentNullException(nameof(logger));
        Time = timeProvider ?? TimeProvider.System;
        _backoff = backoff ?? DefaultBackoff;
    }

    public PlcDriverConfig Config { get; }

    protected ILogger Logger { get; }

    protected TimeProvider Time { get; }

    public IReadOnlyDictionary<string, PlcPointSample> Values => _values;

    /// <summary>Exponential back-off for the given number of consecutive failed attempts.</summary>
    public static TimeSpan DefaultBackoff(int failedAttempts)
    {
        double seconds = Math.Min(MaxBackoff.TotalSeconds, MinBackoff.TotalSeconds * Math.Pow(2, Math.Clamp(failedAttempts, 0, 16)));
        double jitter = 1.0 + ((Random.Shared.NextDouble() * 0.4) - 0.2);
        return TimeSpan.FromSeconds(Math.Min(MaxBackoff.TotalSeconds, seconds * jitter));
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        int failedAttempts = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            SetState(PlcConnectionState.Connecting);
            lock (_healthLock)
            {
                _deliveredThisSession = false;
                _sessionConnectedAt = null;
            }
            long sessionEnded = 0;
            try
            {
                await RunSessionAsync(cancellationToken).ConfigureAwait(false);
                if (!cancellationToken.IsCancellationRequested)
                {
                    RecordError("connection closed");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                RecordError(ex.Message);
                Logger.LogWarning("PLC driver {Driver} ({Kind}, {Endpoint}): {Error}", Config.Name, Config.Kind, Config.Endpoint, ex.Message);
                Logger.LogDebug(ex, "PLC driver {Driver} session failed", Config.Name);
            }
            finally
            {
                sessionEnded = Time.GetTimestamp();
                await CloseSessionAsync().ConfigureAwait(false);
                MarkAllBad();
            }

            if (cancellationToken.IsCancellationRequested) break;

            bool healthy;
            lock (_healthLock)
            {
                healthy = _deliveredThisSession && _sessionConnectedAt is { } connectedAt &&
                    Time.GetElapsedTime(connectedAt, sessionEnded) >= MinHealthySession;
            }
            failedAttempts = healthy ? 0 : failedAttempts + 1;
            var delay = _backoff(Math.Max(0, failedAttempts - 1));
            SetState(PlcConnectionState.Reconnecting);
            Interlocked.Increment(ref _reconnectCount);
            try
            {
                await Task.Delay(delay, Time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        SetState(PlcConnectionState.Stopped);
    }

    /// <summary>
    /// Opens one connection, calls <see cref="MarkConnected"/>, then reads (or waits for notifications)
    /// until the connection is lost or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    protected abstract Task RunSessionAsync(CancellationToken cancellationToken);

    /// <summary>Releases the connection after <see cref="RunSessionAsync"/> ended. Must not throw.</summary>
    protected virtual Task CloseSessionAsync() => Task.CompletedTask;

    protected void MarkConnected()
    {
        lock (_healthLock)
        {
            _lastConnectedAt = Time.GetUtcNow();
            _sessionConnectedAt = Time.GetTimestamp();
        }
        SetState(PlcConnectionState.Connected);
        Logger.LogInformation("PLC driver {Driver} connected to {Endpoint}", Config.Name, Config.Endpoint);
    }

    /// <summary>Stores a raw value of a point, applying the point's scale and offset.</summary>
    protected void StoreValue(PlcPointConfig point, object? rawValue, bool isGood, DateTimeOffset? sourceTimestamp = null)
    {
        var now = Time.GetUtcNow();
        _values[point.Field] = new PlcPointSample(point.Field, PlcValueScaling.Apply(point, rawValue), isGood, sourceTimestamp ?? now);
        lock (_healthLock)
        {
            _lastReadAt = now;
            _readCount++;
            if (isGood) _deliveredThisSession = true;
        }
    }

    /// <summary>Counts a read or connection error without ending the session.</summary>
    protected void RecordError(string message)
    {
        lock (_healthLock)
        {
            _errorCount++;
            _lastError = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(message, 300);
            _lastErrorAt = Time.GetUtcNow();
        }
    }

    /// <summary>Protocol-specific status shown in the health (e.g. the ADS runtime state).</summary>
    protected void SetDetail(string? detail)
    {
        lock (_healthLock) _detail = detail;
    }

    protected void MarkAllBad()
    {
        foreach (var (field, sample) in _values)
        {
            if (sample.IsGood) _values[field] = sample with { IsGood = false };
        }
    }

    private void SetState(PlcConnectionState state)
    {
        lock (_healthLock) _state = state;
    }

    public PlcConnectionState State
    {
        get { lock (_healthLock) return _state; }
    }

    public void RecordPublished(DateTimeOffset at)
    {
        lock (_healthLock)
        {
            _lastPublishedAt = at;
            _publishCount++;
        }
    }

    public PlcDriverHealth GetHealth()
    {
        lock (_healthLock)
        {
            return CompleteHealth(new PlcDriverHealth
            {
                Name = Config.Name,
                Kind = Config.Kind,
                Endpoint = Config.Endpoint,
                State = _state.ToString(),
                Connected = _state == PlcConnectionState.Connected,
                LastConnectedAt = _lastConnectedAt,
                LastReadAt = _lastReadAt,
                LastPublishedAt = _lastPublishedAt,
                ReadCount = _readCount,
                ErrorCount = _errorCount,
                ReconnectCount = _reconnectCount,
                PublishCount = _publishCount,
                LastError = _lastError,
                LastErrorAt = _lastErrorAt,
                Detail = _detail,
                PointsConfigured = Config.Points.Count,
                PointsGood = _values.Values.Count(v => v.IsGood)
            });
        }
    }

    /// <summary>Adds protocol-specific health (called under the health lock; must not call back into the base class).</summary>
    protected virtual PlcDriverHealth CompleteHealth(PlcDriverHealth health) => health;

    public virtual async ValueTask DisposeAsync()
    {
        await CloseSessionAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }
}
