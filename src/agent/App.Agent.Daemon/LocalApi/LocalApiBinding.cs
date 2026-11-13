namespace App.Agent.Daemon.LocalApi;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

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
}
