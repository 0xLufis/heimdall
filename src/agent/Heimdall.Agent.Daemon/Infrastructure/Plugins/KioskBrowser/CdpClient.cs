namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

/// <summary><c>GET /json/version</c> of a Chromium DevTools endpoint.</summary>
public sealed record CdpVersion(string Browser, string ProtocolVersion, string? UserAgent, string? WebSocketDebuggerUrl);

/// <summary>A DevTools target (<c>GET /json/list</c>).</summary>
public sealed record CdpTarget(string Id, string Type, string Url, string Title, string? WebSocketDebuggerUrl);

/// <summary>Chrome DevTools Protocol on a loopback port: health (HTTP) and page control (WebSocket).</summary>
public interface ICdpClient
{
    Task<CdpVersion?> GetVersionAsync(int port, CancellationToken cancellationToken);
    Task<IReadOnlyList<CdpTarget>> GetTargetsAsync(int port, CancellationToken cancellationToken);
    // pageOrigin: the kiosk site's origin. The page commands act on the tab showing that site (see
    // CdpClient.SelectPage), not on whatever tab the browser lists first: a policy-installed extension or a
    // homepage setting can open tabs of its own in the kiosk profile.
    Task NavigateAsync(int port, string url, CancellationToken cancellationToken, string? pageOrigin = null);
    /// <summary>Page.navigate on exactly <paramref name="target"/> (listed on <paramref name="port"/>), not on a page selected again.</summary>
    Task NavigateTargetAsync(CdpTarget target, int port, string url, CancellationToken cancellationToken);
    Task ReloadAsync(int port, bool ignoreCache, CancellationToken cancellationToken, string? pageOrigin = null);
    /// <summary>PNG of the kiosk page (or the first page when none shows the kiosk site).</summary>
    Task<byte[]> CaptureScreenshotAsync(int port, CancellationToken cancellationToken, string? pageOrigin = null);
    /// <summary>Asks the browser to close (Browser.close); false when it was not reachable.</summary>
    Task<bool> CloseBrowserAsync(int port, CancellationToken cancellationToken);
}

/// <summary>
/// Talks to <c>http://127.0.0.1:&lt;port&gt;</c> only. The WebSocket client sends no Origin header, so the
/// browser needs no <c>--remote-allow-origins</c> (which would open DevTools to web pages).
/// </summary>
public sealed class CdpClient : ICdpClient, IDisposable
{
    private const int MaxMessageBytes = 64 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;
    private int _nextId;

    public CdpClient(HttpClient? httpClient = null)
    {
        _ownsClient = httpClient == null;
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    private static Uri Endpoint(int port, string path) => new($"http://127.0.0.1:{port}{path}");

    public async Task<CdpVersion?> GetVersionAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(Endpoint(port, "/json/version"), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            var root = doc.RootElement;
            string? Get(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            string? browser = Get("Browser");
            if (browser == null) return null;
            return new CdpVersion(browser, Get("Protocol-Version") ?? string.Empty, Get("User-Agent"), Get("webSocketDebuggerUrl"));
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task<IReadOnlyList<CdpTarget>> GetTargetsAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(Endpoint(port, "/json/list"), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return Array.Empty<CdpTarget>();
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<CdpTarget>();
            return doc.RootElement.EnumerateArray().Select(t =>
            {
                string Get(string name) => t.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() ?? string.Empty : string.Empty;
                string ws = Get("webSocketDebuggerUrl");
                return new CdpTarget(Get("id"), Get("type"), Get("url"), Get("title"), ws.Length == 0 ? null : ws);
            }).ToList();
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return Array.Empty<CdpTarget>();
        }
    }

    public async Task NavigateAsync(int port, string url, CancellationToken cancellationToken, string? pageOrigin = null)
    {
        var page = await KioskPageAsync(port, pageOrigin, cancellationToken).ConfigureAwait(false);
        await NavigatePageAsync(page, port, url, cancellationToken).ConfigureAwait(false);
    }

    public Task NavigateTargetAsync(CdpTarget target, int port, string url, CancellationToken cancellationToken) =>
        NavigatePageAsync(target.WebSocketDebuggerUrl ?? throw new InvalidOperationException($"DevTools target {target.Id} has no WebSocket."), port, url, cancellationToken);

    private async Task NavigatePageAsync(string pageWebSocketUrl, int port, string url, CancellationToken cancellationToken)
    {
        var result = await SendAsync(pageWebSocketUrl, port, "Page.navigate", new JsonObject { ["url"] = url }, cancellationToken).ConfigureAwait(false);
        if (result?["errorText"] is JsonValue error && error.TryGetValue<string>(out var text) && !string.IsNullOrEmpty(text))
            throw new InvalidOperationException($"Navigation failed: {text}");
    }

    public async Task ReloadAsync(int port, bool ignoreCache, CancellationToken cancellationToken, string? pageOrigin = null)
    {
        var page = await KioskPageAsync(port, pageOrigin, cancellationToken).ConfigureAwait(false);
        await SendAsync(page, port, "Page.reload", new JsonObject { ["ignoreCache"] = ignoreCache }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> CaptureScreenshotAsync(int port, CancellationToken cancellationToken, string? pageOrigin = null)
    {
        var page = await KioskPageAsync(port, pageOrigin, cancellationToken).ConfigureAwait(false);
        var result = await SendAsync(page, port, "Page.captureScreenshot", new JsonObject { ["format"] = "png" }, cancellationToken).ConfigureAwait(false);
        string data = result?["data"]?.GetValue<string>() ?? throw new InvalidOperationException("The browser returned no screenshot.");
        return Convert.FromBase64String(data);
    }

    public async Task<bool> CloseBrowserAsync(int port, CancellationToken cancellationToken)
    {
        var version = await GetVersionAsync(port, cancellationToken).ConfigureAwait(false);
        if (version?.WebSocketDebuggerUrl == null) return false;
        try
        {
            await SendAsync(version.WebSocketDebuggerUrl, port, "Browser.close", null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or InvalidOperationException)
        {
            // The connection drops while the browser closes.
        }
        return true;
    }

    private async Task<string> KioskPageAsync(int port, string? pageOrigin, CancellationToken cancellationToken)
    {
        var targets = await GetTargetsAsync(port, cancellationToken).ConfigureAwait(false);
        var page = SelectPage(targets, pageOrigin)
                   ?? throw new InvalidOperationException("The browser has no page target (DevTools not reachable or no tab open).");
        return page.WebSocketDebuggerUrl!;
    }

    /// <summary>
    /// The page the kiosk commands act on: a page already on <paramref name="pageOrigin"/> (the browser starts on the
    /// terminal URL without the token), else a blank page, else the first page.
    /// </summary>
    public static CdpTarget? SelectPage(IReadOnlyList<CdpTarget> targets, string? pageOrigin)
    {
        var pages = targets.Where(t => t.Type == "page" && t.WebSocketDebuggerUrl != null).ToList();
        if (!string.IsNullOrEmpty(pageOrigin))
        {
            var onSite = pages.FirstOrDefault(t => SameOrigin(t.Url, pageOrigin));
            if (onSite != null) return onSite;
        }
        return pages.FirstOrDefault(t => t.Url is "about:blank" or "") ?? pages.FirstOrDefault();
    }

    /// <summary>Scheme, host and port of an absolute URL (no path, query or token); null when not absolute.</summary>
    public static string? OriginOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? uri.GetLeftPart(UriPartial.Authority)
            : null;

    /// <summary>Whether <paramref name="webSocketUrl"/> is a loopback endpoint on <paramref name="port"/> (where the target was listed).</summary>
    public static bool IsOnPort(string? webSocketUrl, int port) =>
        Uri.TryCreate(webSocketUrl, UriKind.Absolute, out var uri) && IsLoopbackHost(uri.Host) && uri.Port == port;

    private static bool SameOrigin(string url, string origin) =>
        OriginOf(url) is { } o && string.Equals(o, OriginOf(origin) ?? origin, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends one command over a fresh WebSocket and returns its <c>result</c>.</summary>
    private async Task<JsonNode?> SendAsync(string webSocketUrl, int port, string method, JsonObject? parameters, CancellationToken cancellationToken)
    {
        // Only ever connect to the loopback DevTools endpoint the browser announced, on the port it was asked on: an
        // endpoint must not point the command (a URL with the token, say) at another port (review plugins-10).
        if (!Uri.TryCreate(webSocketUrl, UriKind.Absolute, out var uri) || !IsLoopbackHost(uri.Host))
            throw new InvalidOperationException("DevTools WebSocket URL is not on the loopback interface.");
        if (uri.Port != port)
            throw new InvalidOperationException($"DevTools WebSocket URL is not on DevTools port {port}.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);

        int id = Interlocked.Increment(ref _nextId);
        var message = new JsonObject { ["id"] = id, ["method"] = method };
        if (parameters != null) message["params"] = parameters;
        await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);

        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var stream = new MemoryStream();
            WebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close)
                {
                    if (method == "Browser.close") return null;
                    throw new InvalidOperationException("DevTools closed the connection.");
                }
                await stream.WriteAsync(buffer.AsMemory(0, received.Count), timeout.Token).ConfigureAwait(false);
                if (stream.Length > MaxMessageBytes) throw new InvalidOperationException("DevTools message too large.");
            }
            while (!received.EndOfMessage);

            var reply = JsonNode.Parse(stream.ToArray()) as JsonObject;
            if (reply?["id"] is JsonValue replyId && replyId.TryGetValue<int>(out var rid) && rid == id)
            {
                if (reply["error"] is JsonObject error)
                    throw new InvalidOperationException($"DevTools {method} failed: {error["message"]?.GetValue<string>()}");
                await CloseOutputQuietlyAsync(socket, timeout.Token).ConfigureAwait(false);
                return reply["result"];
            }
            // Events and other replies are ignored.
        }
    }

    /// <summary>
    /// Sends the close frame without waiting for the peer's (review sweep-04): the reply is in hand, and CloseAsync
    /// waits for the peer's close frame with no deadline, so an endpoint that answered the command but never the close
    /// held the caller (the kiosk stop path among them) forever. Disposing the socket afterwards drops the connection.
    /// </summary>
    private static async Task CloseOutputQuietlyAsync(ClientWebSocket socket, CancellationToken cancellationToken)
    {
        if (socket.State != WebSocketState.Open) return;
        try
        {
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // The command is done; the connection is dropped on dispose.
        }
    }

    private static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));

    public void Dispose()
    {
        if (_ownsClient) _http.Dispose();
    }
}
