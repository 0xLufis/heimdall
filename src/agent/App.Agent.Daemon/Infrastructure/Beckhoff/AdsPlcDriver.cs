namespace App.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging;

/// <summary>
/// Beckhoff TwinCAT ADS driver. Per connection it connects to <c>AmsNetId:port</c> through the host's
/// AMS router or the embedded router (<see cref="AdsRouterService"/>), reads every configured symbol
/// by name once, then either registers an on-change device notification per symbol
/// (<c>ReadMode = Notification</c>) or reads all symbols every publish interval (<c>Poll</c>). The ADS
/// state is read every few seconds as a keep-alive; when it fails the connection ends and
/// <see cref="PlcDriverBase"/> reconnects with back-off. Unknown symbols are reported and skipped. A
/// structured symbol (STRUCT, function block, an array of them) has no value: the point is bad, the error
/// says "structure not supported", and no notification is registered for it.
/// Values are good only while the runtime is in <c>Run</c> (in any other state the program does not
/// run and its variables are not live). When the runtime returns to <c>Run</c>, or the target
/// invalidates the notifications (program download), the session ends, so the next one reloads the
/// symbols and registers the notifications again instead of keeping handles that no longer fire.
/// </summary>
public sealed class AdsPlcDriver : PlcDriverBase
{
    /// <summary>How often the ADS state is read to detect a lost target.</summary>
    public static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(5);

    /// <summary>The ADS state of a running PLC program.</summary>
    public const string RunState = "Run";

    private readonly IAdsConnectionFactory _factory;
    private readonly TimeSpan _keepAliveInterval;
    private IAdsConnection? _connection;
    private volatile bool _running;

    public AdsPlcDriver(PlcDriverConfig config, IAdsConnectionFactory factory, ILogger logger, TimeProvider? timeProvider = null,
        Func<int, TimeSpan>? backoff = null, TimeSpan? keepAliveInterval = null)
        : base(config, logger, timeProvider, backoff)
    {
        _factory = factory;
        _keepAliveInterval = keepAliveInterval ?? DefaultKeepAliveInterval;
    }

    private AdsDriverOptions Options => Config.Ads ?? new AdsDriverOptions();

    /// <summary>The ADS state read last (<c>Run</c>, <c>Stop</c>, ...), or null before the first read.</summary>
    public string? RuntimeState { get; private set; }

    private static bool IsRun(string? state) => string.Equals(state, RunState, StringComparison.OrdinalIgnoreCase);

    protected override async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        var connection = _factory.Create(Config);
        _connection = connection;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        string? invalidation = null;
        void OnInvalidated(object? sender, string reason)
        {
            if (Interlocked.CompareExchange(ref invalidation, reason, null) != null) return;
            try
            {
                session.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The session already ended.
            }
        }

        connection.Invalidated += OnInvalidated;
        try
        {
            await RunConnectedAsync(connection, session.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && Volatile.Read(ref invalidation) != null)
        {
            Logger.LogInformation("ADS driver {Driver}: {Reason}; reconnecting", Config.Name, invalidation);
            throw new AdsSessionInvalidatedException($"{invalidation}: reconnecting to reload the symbols and notifications");
        }
        finally
        {
            connection.Invalidated -= OnInvalidated;
        }
    }

    private async Task RunConnectedAsync(IAdsConnection connection, CancellationToken cancellationToken)
    {
        await connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        RuntimeState = await connection.ReadStateAsync(cancellationToken).ConfigureAwait(false);
        _running = IsRun(RuntimeState);
        SetDetail($"ADS state {RuntimeState}");
        MarkConnected();
        if (!_running) RecordError($"ADS state {RuntimeState}: the PLC program does not run, its values are not live");

        bool notify = !string.Equals(Options.ReadMode, "Poll", StringComparison.OrdinalIgnoreCase);
        foreach (var point in Config.Points)
        {
            bool plain = await ReadPointAsync(connection, point, cancellationToken).ConfigureAwait(false);
            if (!notify || !plain) continue;
            var captured = point;
            try
            {
                await connection.SubscribeAsync(point.Address, point.SamplingIntervalMs ?? Config.PublishIntervalMs,
                    value => StoreRead(captured, value), cancellationToken).ConfigureAwait(false);
            }
            catch (AdsSymbolException ex)
            {
                // Readable but not monitorable: no notification will replace the value read above.
                StoreValue(point, null, false);
                RecordError(ex.Message);
            }
        }

        var pollInterval = TimeSpan.FromMilliseconds(Math.Max(50, Config.PublishIntervalMs));
        long lastKeepAlive = Time.GetTimestamp(); // monotonic: a wall-clock step does not delay it
        while (!cancellationToken.IsCancellationRequested)
        {
            var wait = notify ? _keepAliveInterval : (pollInterval < _keepAliveInterval ? pollInterval : _keepAliveInterval);
            await Task.Delay(wait, Time, cancellationToken).ConfigureAwait(false);

            if (!notify)
            {
                foreach (var point in Config.Points) await ReadPointAsync(connection, point, cancellationToken).ConfigureAwait(false);
            }

            if (Time.GetElapsedTime(lastKeepAlive) >= _keepAliveInterval)
            {
                // Throws when the target or the route is gone: the session ends and reconnects.
                var state = await connection.ReadStateAsync(cancellationToken).ConfigureAwait(false);
                if (state != RuntimeState) OnRuntimeStateChanged(state);
                lastKeepAlive = Time.GetTimestamp();
            }
        }
    }

    /// <summary>
    /// Leaving <c>Run</c> marks the values bad (the program no longer updates them); returning to
    /// <c>Run</c> ends the session: a restarted runtime or a downloaded program may have dropped or
    /// moved the notification handles, so they are registered again on a fresh connection.
    /// </summary>
    private void OnRuntimeStateChanged(string state)
    {
        string? old = RuntimeState;
        Logger.LogInformation("ADS driver {Driver}: runtime state {Old} -> {New}", Config.Name, old, state);
        bool wasRunning = _running;
        RuntimeState = state;
        _running = IsRun(state);
        SetDetail($"ADS state {state}");
        if (wasRunning && !_running)
        {
            MarkAllBad();
            RecordError($"ADS state {old} -> {state}: the PLC program stopped, its values are not live");
        }
        else if (!wasRunning && _running)
        {
            throw new AdsSessionInvalidatedException($"ADS state {old} -> {state}: the PLC program started again; reconnecting to reload the symbols and notifications");
        }
    }

    /// <summary>Reads a point; false when its value has no plain form (a structure), so there is nothing to subscribe to.</summary>
    private async Task<bool> ReadPointAsync(IAdsConnection connection, PlcPointConfig point, CancellationToken cancellationToken)
    {
        try
        {
            return StoreRead(point, await connection.ReadAsync(point.Address, cancellationToken).ConfigureAwait(false));
        }
        catch (AdsSymbolException ex)
        {
            StoreValue(point, null, false);
            RecordError(ex.Message);
            return true;
        }
    }

    /// <summary>
    /// Stores a value read or notified. A structure (or another value without a plain form) is no value and bad,
    /// never its raw memory or type name as a good value. Returns false in that case.
    /// </summary>
    private bool StoreRead(PlcPointConfig point, object? value)
    {
        if (AdsValueConverter.TryToPlain(value, out var plain))
        {
            StoreValue(point, plain, _running);
            return true;
        }
        StoreValue(point, null, false);
        string type = value is AdsStructureValue structure ? $" {structure.TypeName}" : string.Empty;
        RecordError($"symbol {point.Address} ({point.Field}): structure{type} not supported; configure its members as points");
        return false;
    }

    protected override async Task CloseSessionAsync()
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection == null) return;
        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "Closing the ADS connection of {Driver} failed", Config.Name);
        }
    }
}
