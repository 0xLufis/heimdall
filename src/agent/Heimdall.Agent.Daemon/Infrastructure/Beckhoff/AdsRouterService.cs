namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Microsoft.Extensions.Logging;
using TwinCAT.Ads;
using TwinCAT.Ads.Configuration;
using TwinCAT.Ads.TcpRouter;

/// <summary>
/// Beckhoff's managed AMS/TCP router (<c>Beckhoff.TwinCAT.Ads.TcpRouter</c>) inside the agent, for
/// hosts without a TwinCAT router (Linux, Windows without TwinCAT XAR). Started on first use by an ADS
/// driver with <c>RouterMode = Embedded</c>; it listens on the AMS/TCP port 48898 for the PLCs and the
/// agent's ADS clients (TCP loopback, also on Linux; there is no setting for the port), so it cannot run next to a
/// TwinCAT router or the dev ADS simulation server (both use 48898). One local AMS Net ID per agent:
/// every embedded driver must configure the same <c>LocalAmsNetId</c>. The PLC needs a static route
/// back to this Net ID and the host's IP address (TwinCAT XAE: Routes / Add Route, or
/// <c>StaticRoutes.xml</c>). A router that could not start (the port is taken) is not kept, and one
/// that stopped is started again: the next connect attempt of a driver tries again.
/// <para>Not verified against a PLC (none is available to the test suite).</para>
/// </summary>
public sealed class AdsRouterService : IAsyncDisposable
{
    /// <summary>How long a start may take, in seconds, before it counts as failed.</summary>
    public const int StartTimeoutSeconds = 10;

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

    /// <summary>True while the embedded router runs.</summary>
    public bool IsRunning => _router?.IsRunning == true;

    /// <summary>
    /// Starts the router when it does not run (first use, a failed or stopped start) and adds the route to
    /// the driver's target (once per target and router). Throws when the router does not start.
    /// </summary>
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
            if (_router?.IsRunning == true && !string.Equals(_localNetId, local, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"the embedded ADS router already runs as {_localNetId}; all embedded ADS drivers must use the same LocalAmsNetId");
            }
            if (_router?.IsRunning != true)
            {
                if (_router != null) _logger.LogWarning("The embedded ADS router stopped; starting it again");
                await StopRouterAsync().ConfigureAwait(false);
                await StartRouterAsync(local, cancellationToken).ConfigureAwait(false);
            }

            if (_routes.Add(remoteNetId))
            {
                _router!.AddRoute(new Route(config.Name, AmsNetId.Parse(remoteNetId), remoteHost));
                _logger.LogInformation("Embedded ADS router: route {Name} to {NetId} at {Host}", config.Name, remoteNetId, remoteHost);
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Starts a router and keeps it only once it runs; otherwise stops it again and throws.</summary>
    private async Task StartRouterAsync(string local, CancellationToken cancellationToken)
    {
        // The local ADS clients reach the router over TCP loopback (127.0.0.1:48898). The library's default on Linux is a
        // Unix socket at /run/ams/tcsyssrv.ams.sock (TwinCAT for Linux), which does not exist on a host without TwinCAT
        // (or is not writable for the agent's user): the bind fails and the router ends right after the start.
        var router = new AmsTcpIpRouter(AmsNetId.Parse(local), ChannelPortType.Loopback, _loggerFactory);
        var cts = new CancellationTokenSource();
        var token = cts.Token;
        var task = Task.Run(() => router.StartAsync(token), CancellationToken.None);
        try
        {
            var started = Stopwatch.StartNew();
            while (!router.IsRunning && !task.IsCompleted && started.Elapsed < TimeSpan.FromSeconds(StartTimeoutSeconds))
            {
                await Task.Delay(50, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            await StopAsync(router, cts, task).ConfigureAwait(false);
            throw;
        }

        if (!router.IsRunning)
        {
            var error = task.IsFaulted ? task.Exception?.GetBaseException() : null;
            string reason = error?.Message ?? (task.IsCompleted ? "it ended right after the start" : $"not running after {StartTimeoutSeconds} s");
            await StopAsync(router, cts, task).ConfigureAwait(false);
            throw new InvalidOperationException($"the embedded ADS router did not start ({reason}); is TCP 48898 used by another AMS router?", error);
        }

        _router = router;
        _routerCts = cts;
        _routerTask = task;
        _localNetId = local;
        _routes.Clear();
        _logger.LogInformation("Embedded ADS router started with local AMS Net ID {NetId}", local);
    }

    /// <summary>Stops the current router (if any) and forgets it and its routes.</summary>
    private async Task StopRouterAsync()
    {
        var router = _router;
        var cts = _routerCts;
        var task = _routerTask;
        _router = null;
        _routerCts = null;
        _routerTask = null;
        _localNetId = null;
        _routes.Clear();
        if (router != null) await StopAsync(router, cts, task).ConfigureAwait(false);
    }

    private async Task StopAsync(AmsTcpIpRouter router, CancellationTokenSource? cts, Task? task)
    {
        try
        {
            router.Stop();
            if (cts != null) await cts.CancelAsync().ConfigureAwait(false);
            if (task != null) await task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Stopping the embedded ADS router failed");
        }
        finally
        {
            cts?.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopRouterAsync().ConfigureAwait(false);
    }
}
