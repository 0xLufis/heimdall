namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The HTTP handler of <c>http.request</c>. The address check sits in the connect step, after name resolution, so a
/// loopback-only plugin cannot reach another host through a name that resolves elsewhere (DNS rebinding) or through a
/// redirect (redirects are not followed). No proxy, no cookies, no automatic decompression.
/// </summary>
public static class LuaHttpHandlers
{
    public static HttpMessageHandler Create(bool loopbackOnly) => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.Zero,
        ConnectTimeout = LuaLimits.MaxHttpTimeout,
        ConnectCallback = (context, cancellationToken) => ConnectAsync(context.DnsEndPoint, loopbackOnly, cancellationToken)
    };

    /// <summary>Connects to the first permitted address of <paramref name="endpoint"/>; refuses when none is permitted.</summary>
    public static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, bool loopbackOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        IPAddress[] addresses = IPAddress.TryParse(endpoint.Host, out var literal)
            ? new[] { literal }
            : await Dns.GetHostAddressesAsync(endpoint.Host, cancellationToken).ConfigureAwait(false);
        var permitted = addresses.Where(a => !loopbackOnly || IPAddress.IsLoopback(a)).ToList();
        if (permitted.Count == 0)
            throw new HttpRequestException(loopbackOnly
                ? $"'{endpoint.Host}' is not a loopback address; the plugin may reach the local host only (capability 'network' for other hosts)."
                : $"'{endpoint.Host}' did not resolve.");

        Exception? last = null;
        foreach (var address in permitted)
        {
            Socket? socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), cancellationToken).ConfigureAwait(false);
                var stream = new NetworkStream(socket, ownsSocket: true);
                socket = null;   // the stream owns it now
                return stream;
            }
            catch (SocketException ex)
            {
                last = ex;
            }
            finally
            {
                socket?.Dispose();
            }
        }
        throw new HttpRequestException($"Could not connect to '{endpoint.Host}': {last?.Message}", last);
    }
}
