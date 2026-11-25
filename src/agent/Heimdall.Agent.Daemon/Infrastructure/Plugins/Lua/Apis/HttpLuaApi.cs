namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using Heimdall.Contracts.Plugins;
using MoonSharp.Interpreter;

/// <summary>
/// <c>http.request{ url, method, headers, body, timeout_ms }</c>: one HTTP(S) request. Capability <c>network</c> reaches
/// any host; <c>network.loopback</c> or <c>localapi</c> reach the local host only (checked on the resolved address, see
/// <see cref="LuaHttpHandlers"/>); without either the function answers nil. Redirects are not followed, bodies are text
/// and bounded, and the request waits at most the time left of the plugin's call budget.
/// </summary>
public static class HttpLuaApi
{
    private static readonly string[] Methods = { "GET", "POST", "PUT", "PATCH", "DELETE", "HEAD" };

    public static void Register(Script script, LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        var http = new Table(script);
        http["request"] = DynValue.NewCallback((_, args) =>
        {
            bool any = ctx.Has(PluginCapabilityNames.Network);
            bool loopback = ctx.Has(PluginCapabilityNames.NetworkLoopback) || ctx.Has(PluginCapabilityNames.LocalApi);
            if (!any && !loopback)
            {
                ctx.Allows("http.request", PluginCapabilityNames.Network);
                return LuaApiContext.Denied(PluginCapabilityNames.Network);
            }

            var options = LuaApiContext.TableArg(args, 0);
            if (options == null && LuaApiContext.String(args, 0) is { } bare)
            {
                options = new Table(script);
                options["url"] = bare;
            }
            if (options == null) return LuaApiContext.Refuse("expected { url = ..., method = ..., headers = ..., body = ..., timeout_ms = ... }");
            if (options.Get("url") is not { Type: DataType.String } urlValue || !Uri.TryCreate(urlValue.String, UriKind.Absolute, out var url)
                || (url.Scheme != Uri.UriSchemeHttp && url.Scheme != Uri.UriSchemeHttps))
                return LuaApiContext.Refuse("url must be an absolute http:// or https:// URL");
            string method = options.Get("method") is { Type: DataType.String } m ? m.String.Trim().ToUpperInvariant() : "GET";
            if (!Methods.Contains(method)) return LuaApiContext.Refuse($"method must be one of {string.Join(", ", Methods)}");
            string? body = options.Get("body") is { Type: DataType.String } b ? b.String : null;
            if (body != null && Encoding.UTF8.GetByteCount(body) > LuaLimits.MaxHttpBodyBytes)
                return LuaApiContext.Refuse($"the body is larger than {LuaLimits.MaxHttpBodyBytes} bytes");
            var timeout = options.Get("timeout_ms") is { Type: DataType.Number } t && t.Number > 0
                ? TimeSpan.FromMilliseconds(Math.Min(t.Number, LuaLimits.MaxHttpTimeout.TotalMilliseconds))
                : LuaLimits.DefaultHttpTimeout;
            timeout = ctx.RemainingBudget(timeout);
            if (timeout <= TimeSpan.Zero) return LuaApiContext.Refuse("the call's time budget is spent");

            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            if (body != null)
            {
                string contentType = "text/plain";
                if (options.Get("headers") is { Type: DataType.Table } h && h.Table.Pairs.FirstOrDefault(p => string.Equals(p.Key.CastToString(), "Content-Type", StringComparison.OrdinalIgnoreCase)) is { Value: { Type: DataType.String } ct })
                    contentType = ct.String;
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.Remove("Content-Type");
                request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            if (options.Get("headers") is { Type: DataType.Table } headers)
            {
                foreach (var pair in headers.Table.Pairs)
                {
                    string? name = pair.Key.CastToString();
                    string? value = pair.Value.CastToString();
                    if (string.IsNullOrWhiteSpace(name) || value == null || string.Equals(name, "Content-Type", StringComparison.OrdinalIgnoreCase)) continue;
                    if (name.Any(char.IsControl) || value.Any(c => c is '\r' or '\n')) return LuaApiContext.Refuse($"header '{name}' contains control characters");
                    if (!request.Headers.TryAddWithoutValidation(name, value)) return LuaApiContext.Refuse($"header '{name}' is not allowed");
                }
            }

            using var handler = (ctx.Services.HttpHandlerFactory ?? LuaHttpHandlers.Create)(!any);
            using var client = new HttpClient(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ctx.Guard?.CancellationToken ?? CancellationToken.None);
            cancel.CancelAfter(timeout);
            try
            {
                // A Lua call is synchronous: the host call blocks the script's own thread (never the agent's), bounded by the
                // time left of the call budget.
                using var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancel.Token).GetAwaiter().GetResult();
                var text = ReadCapped(response, cancel.Token, out bool truncated);
                var result = new Table(script);
                result["status"] = (int)response.StatusCode;
                result["ok"] = response.IsSuccessStatusCode;
                var responseHeaders = new Table(script);
                foreach (var header in response.Headers.Concat(response.Content.Headers))
                    responseHeaders[header.Key.ToLowerInvariant()] = string.Join(", ", header.Value);
                result["headers"] = responseHeaders;
                result["body"] = text;
                result["truncated"] = truncated;
                return DynValue.NewTable(result);
            }
            catch (OperationCanceledException)
            {
                return LuaApiContext.Refuse($"timed out after {timeout.TotalMilliseconds:0} ms");
            }
            catch (HttpRequestException ex)
            {
                return LuaApiContext.Refuse(ex.InnerException is HttpRequestException inner ? inner.Message : ex.Message);
            }
        }, "http.request");
        script.Globals["http"] = http;
    }

    private static string ReadCapped(HttpResponseMessage response, CancellationToken cancellationToken, out bool truncated)
    {
        using var stream = response.Content.ReadAsStream(cancellationToken);
        var buffer = new byte[LuaLimits.MaxHttpBodyBytes + 1];
        int total = 0, read;
        // Read with the request's cancellation, so a slow body cannot outlast the call budget.
        while (total < buffer.Length && (read = stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), cancellationToken).AsTask().GetAwaiter().GetResult()) > 0) total += read;
        truncated = total > LuaLimits.MaxHttpBodyBytes;
        return Encoding.UTF8.GetString(buffer, 0, Math.Min(total, LuaLimits.MaxHttpBodyBytes));
    }
}
