namespace App.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging;
using TwinCAT.Ads;
using TwinCAT.Ads.Configuration;
using TwinCAT.Ads.TcpRouter;

/// <summary>
/// Beckhoff's managed AMS/TCP router (<c>Beckhoff.TwinCAT.Ads.TcpRouter</c>) inside the agent, for
/// hosts without a TwinCAT router (Linux, Windows without TwinCAT XAR). Started on first use by an ADS
/// driver with <c>RouterMode = Embedded</c>; it listens on TCP <c>RouterTcpPort</c> (48898) for the
/// PLCs and on the loopback router port for the agent's ADS clients, so it cannot run next to a
/// TwinCAT router or the dev ADS simulation server (both use 48898). One local AMS Net ID per agent:
/// every embedded driver must configure the same <c>LocalAmsNetId</c>. The PLC needs a static route
/// back to this Net ID and the host's IP address (TwinCAT XAE: Routes / Add Route, or
/// <c>StaticRoutes.xml</c>).
/// <para>Not verified against a PLC (none is available to the test suite).</para>
/// </summary>
public sealed class AdsRouterService : IAsyncDisposable
{
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly HashSet<string> _routes = new(StringComparer.OrdinalIgnoreCase);
    private AmsTcpIpRouter? _router;
    private CancellationTokenSource? _routerCts;
    private Task? _routerTask;
    private string? _localNetId;

    public AdsRouterService(ILoggerFactory loggerFactory)
    {
        _loggerFactory = loggerFactory;
        _logger = loggerFactory.CreateLogger<AdsRouterService>();
    }

    /// <summary>True once the embedded router was started.</summary>
    public bool IsRunning => _router?.IsRunning == true;

    /// <summary>Starts the router (once) and adds the route to the driver's target (once per target).</summary>
    public async Task EnsureRouteAsync(PlcDriverConfig config, CancellationToken cancellationToken)
    {
        var options = config.Ads ?? new AdsDriverOptions();
        var local = (options.LocalAmsNetId ?? string.Empty).Trim();
        var remoteHost = (options.RemoteHost ?? string.Empty).Trim();
        if (local.Length == 0 || remoteHost.Length == 0)
        {
            throw new InvalidOperationException("RouterMode Embedded needs Ads.LocalAmsNetId and Ads.RemoteHost");
        }
        var (remoteNetId, _) = PlcMemoryBlockBuilder.SplitAmsAddress(config.Endpoint);

        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_router == null)
            {
                var router = new AmsTcpIpRouter(AmsNetId.Parse(local), _loggerFactory);
                _routerCts = new CancellationTokenSource();
                var token = _routerCts.Token;
                _routerTask = Task.Run(() => router.StartAsync(token), CancellationToken.None);
                _router = router;
                _localNetId = local;
                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (!router.IsRunning && !_routerTask.IsCompleted && DateTime.UtcNow < deadline)
                {
                    await Task.Delay(50, cancellationToken).ConfigureAwait(false);
                }
                if (_routerTask.IsFaulted) await _routerTask.ConfigureAwait(false); // surfaces the start error
                _logger.LogInformation("Embedded ADS router started with local AMS Net ID {NetId}", local);
            }
            else if (!string.Equals(_localNetId, local, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"the embedded ADS router already runs as {_localNetId}; all embedded ADS drivers must use the same LocalAmsNetId");
            }

            if (_routes.Add(remoteNetId))
            {
                _router.AddRoute(new Route(config.Name, AmsNetId.Parse(remoteNetId), remoteHost));
                _logger.LogInformation("Embedded ADS router: route {Name} to {NetId} at {Host}", config.Name, remoteNetId, remoteHost);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        var router = _router;
        _router = null;
        if (router == null) return;
        try
        {
            router.Stop();
            if (_routerCts != null) await _routerCts.CancelAsync().ConfigureAwait(false);
            if (_routerTask != null) await _routerTask.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stopping the embedded ADS router failed");
        }
        finally
        {
            _routerCts?.Dispose();
        }
    }
}
