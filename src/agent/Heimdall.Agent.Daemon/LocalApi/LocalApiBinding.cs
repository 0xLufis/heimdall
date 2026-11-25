namespace Heimdall.Agent.Daemon.LocalApi;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

/// <summary>Where the agent's local HTTP API listens.</summary>
public static class LocalApiBinding
{
    /// <summary>Environment variable overriding the listen URLs (semicolon-separated, ASP.NET Core syntax).</summary>
    public const string UrlsEnvironmentVariable = "AGENT_URLS";

    /// <summary>Default: loopback only. Containers and test VMs that publish the port set <c>AGENT_URLS</c> explicitly.</summary>
    public const string DefaultUrls = "http://127.0.0.1:5998";

    /// <summary>The configured URLs, or <see cref="DefaultUrls"/>.</summary>
    public static string ResolveUrls(Func<string, string?> getEnvironmentVariable)
    {
        string? configured = getEnvironmentVariable(UrlsEnvironmentVariable);
        return string.IsNullOrWhiteSpace(configured) ? DefaultUrls : configured.Trim();
    }

    /// <summary>The listen URLs whose host is not a loopback address or <c>localhost</c>.</summary>
    public static IReadOnlyList<string> NonLoopbackUrls(string urls)
    {
        return urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(url => !IsLoopbackUrl(url))
            .ToList();
    }

    private static bool IsLoopbackUrl(string url)
    {
        // Wildcards ("http://*:5998", "http://+:5998") are not valid Uri hosts; treat them as non-loopback.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        return IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    /// <summary>Environment variable with further host names the local API answers to (comma- or semicolon-separated).</summary>
    public const string AllowedHostsEnvironmentVariable = "AGENT_ALLOWED_HOSTS";

    /// <summary>
    /// The host names (besides IP addresses) a request's <c>Host</c> may carry: <c>localhost</c>, this
    /// machine's name, the host names of the listen URLs and <c>AGENT_ALLOWED_HOSTS</c>.
    /// </summary>
    public static IReadOnlySet<string> AllowedHostNames(string urls, Func<string, string?> getEnvironmentVariable, string machineName)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "localhost" };
        if (!string.IsNullOrWhiteSpace(machineName)) names.Add(machineName.Trim());
        foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.HostNameType == UriHostNameType.Dns) names.Add(uri.Host);
        }
        foreach (var name in (getEnvironmentVariable(AllowedHostsEnvironmentVariable) ?? string.Empty)
                     .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            names.Add(name.TrimEnd('.'));
        }
        return names;
    }

    /// <summary>
    /// True when a request with this <c>Host</c> header may be served. A web page that rebinds its own
    /// domain name to 127.0.0.1 (DNS rebinding) reaches the API as a same-origin caller but still sends its
    /// domain as <c>Host</c>, so only IP addresses (a page can only be served from an address it does not
    /// control by the agent itself) and the known names are answered.
    /// </summary>
    public static bool IsAllowedHost(string? host, IReadOnlySet<string> allowedNames)
    {
        if (string.IsNullOrEmpty(host)) return true; // HTTP/1.0 without Host: not a browser
        string name = host.Trim();
        if (name.StartsWith('[') && name.EndsWith(']')) name = name[1..^1];
        if (IPAddress.TryParse(name, out _)) return true;
        return allowedNames.Contains(name.TrimEnd('.'));
    }

    /// <summary>Answers 400 to requests whose <c>Host</c> is not <see cref="IsAllowedHost">allowed</see>, before any route runs.</summary>
    public static IApplicationBuilder UseLocalApiHostFilter(this IApplicationBuilder app, IReadOnlySet<string> allowedNames,
        Microsoft.Extensions.Logging.ILogger? logger = null)
    {
        var refusals = new Heimdall.Agent.Daemon.Infrastructure.RepeatedFailureLog();
        return app.Use(async (context, next) =>
        {
            if (IsAllowedHost(context.Request.Host.Host, allowedNames))
            {
                await next(context);
                return;
            }

            if (refusals.Fail(out int count, out _) && logger != null)
            {
                logger.LogWarning("Local API refused a request for host {Host} ({Count} so far): not an IP address, localhost, this machine's name or {Variable}.",
                    context.Request.Host.Host, count, AllowedHostsEnvironmentVariable);
            }
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Host not allowed");
        });
    }
}
