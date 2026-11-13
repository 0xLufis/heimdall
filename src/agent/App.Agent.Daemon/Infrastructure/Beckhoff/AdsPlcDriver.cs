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
/// <see cref="PlcDriverBase"/> reconnects with back-off. Unknown symbols are reported and skipped.
/// </summary>
public sealed class AdsPlcDriver : PlcDriverBase
{
    /// <summary>How often the ADS state is read to detect a lost target.</summary>
    public static readonly TimeSpan DefaultKeepAliveInterval = TimeSpan.FromSeconds(5);

    private readonly IAdsConnectionFactory _factory;
    private readonly TimeSpan _keepAliveInterval;
    private IAdsConnection? _connection;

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

    protected override async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        var connection = _factory.Create(Config);
        _connection = connection;
        await connection.ConnectAsync(cancellationToken).ConfigureAwait(false);
        RuntimeState = await connection.ReadStateAsync(cancellationToken).ConfigureAwait(false);
        SetDetail($"ADS state {RuntimeState}");
        MarkConnected();

        bool notify = !string.Equals(Options.ReadMode, "Poll", StringComparison.OrdinalIgnoreCase);
        foreach (var point in Config.Points)
        {
            await ReadPointAsync(connection, point, cancellationToken).ConfigureAwait(false);
            if (!notify) continue;
            var captured = point;
            try
            {
                await connection.SubscribeAsync(point.Address, point.SamplingIntervalMs ?? Config.PublishIntervalMs,
                    value => StoreValue(captured, AdsValueConverter.ToPlain(value), true), cancellationToken).ConfigureAwait(false);
            }
            catch (AdsSymbolException ex)
            {
                RecordError(ex.Message);
            }
        }

        var pollInterval = TimeSpan.FromMilliseconds(Math.Max(50, Config.PublishIntervalMs));
        var nextKeepAlive = Time.GetUtcNow() + _keepAliveInterval;
        while (!cancellationToken.IsCancellationRequested)
        {
            var wait = notify ? _keepAliveInterval : (pollInterval < _keepAliveInterval ? pollInterval : _keepAliveInterval);
            await Task.Delay(wait, Time, cancellationToken).ConfigureAwait(false);

            if (!notify)
            {
                foreach (var point in Config.Points) await ReadPointAsync(connection, point, cancellationToken).ConfigureAwait(false);
            }

            if (Time.GetUtcNow() >= nextKeepAlive)
            {
                // Throws when the target or the route is gone: the session ends and reconnects.
                var state = await connection.ReadStateAsync(cancellationToken).ConfigureAwait(false);
                if (state != RuntimeState)
                {
                    Logger.LogInformation("ADS driver {Driver}: runtime state {Old} -> {New}", Config.Name, RuntimeState, state);
                    RuntimeState = state;
                    SetDetail($"ADS state {state}");
                }
                nextKeepAlive = Time.GetUtcNow() + _keepAliveInterval;
            }
        }
    }

    private async Task ReadPointAsync(IAdsConnection connection, PlcPointConfig point, CancellationToken cancellationToken)
    {
        try
        {
            StoreValue(point, AdsValueConverter.ToPlain(await connection.ReadAsync(point.Address, cancellationToken).ConfigureAwait(false)), true);
        }
        catch (AdsSymbolException ex)
        {
            StoreValue(point, null, false);
            RecordError(ex.Message);
        }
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
