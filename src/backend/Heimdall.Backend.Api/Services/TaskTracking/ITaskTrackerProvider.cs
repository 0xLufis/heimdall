using System.Net;
using System.Text.Json;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>A task as a tracker reports it, with the normalized <see cref="TaskStatusCategories"/> value.</summary>
public sealed record ExternalTaskSnapshot(
    string Key,
    string? ExternalId,
    string? Title,
    string? Status,
    string StatusCategory,
    string? Assignee,
    string? Url);

/// <summary>A task to create from a ticket. Priority / severity are canonical board values (the native board uses them).</summary>
public sealed record NewExternalTask(
    string Title,
    string? Description,
    string? Assignee,
    DateTimeOffset? DueAt,
    string? ProjectKey,
    string? IssueType,
    string? OrganizationId,
    string? CreatedBy,
    string? Priority = null,
    string? Severity = null);

/// <summary>
/// One kind of task tracker: the built-in Heimdall board, Jira, or a generic REST tracker. Providers are
/// stateless; the connection (base URL, credentials, settings) is passed per call (null for the native board).
/// HTTP goes through <see cref="TaskTrackerHttp.ClientName"/> from <see cref="IHttpClientFactory"/> (timeout,
/// no redirects), so tests replace the handler.
/// </summary>
public interface ITaskTrackerProvider
{
    /// <summary><see cref="TaskTrackerProviders"/> value this provider serves.</summary>
    string Provider { get; }

    /// <summary>Whether <see cref="CreateTaskAsync"/> is supported.</summary>
    bool CanCreate { get; }

    /// <summary>The task key in a key, id or browse URL a user pasted; null when it is not recognizable.</summary>
    string? ParseKey(TaskTrackerConnection? connection, string keyOrUrl);

    /// <summary>The task, or null when the tracker does not know it.</summary>
    /// <exception cref="TaskTrackerException">The tracker could not be reached or refused the request.</exception>
    Task<ExternalTaskSnapshot?> GetTaskAsync(TaskTrackerConnection? connection, string key, CancellationToken cancellationToken = default);

    /// <exception cref="TaskTrackerException">The tracker could not be reached or refused the request.</exception>
    /// <exception cref="NotSupportedException">The provider cannot create tasks.</exception>
    Task<ExternalTaskSnapshot> CreateTaskAsync(TaskTrackerConnection? connection, NewExternalTask task, CancellationToken cancellationToken = default);

    /// <summary>Checks the connection's credentials; returns a short description (e.g. the account name).</summary>
    /// <exception cref="TaskTrackerException">The check failed.</exception>
    Task<string> TestAsync(TaskTrackerConnection connection, CancellationToken cancellationToken = default);

    /// <summary>
    /// The tasks an inbound webhook payload reports (already authenticated). A snapshot without a status
    /// (<see cref="ExternalTaskSnapshot.Status"/> null and category Unknown) is re-read from the tracker by the caller.
    /// </summary>
    IReadOnlyList<ExternalTaskSnapshot> ParseWebhook(TaskTrackerConnection connection, JsonElement payload);
}

/// <summary>A tracker could not be reached, timed out, or refused the request (credentials, permissions, validation).</summary>
public sealed class TaskTrackerException : Exception
{
    /// <summary>HTTP status the tracker answered, when it answered.</summary>
    public int? StatusCode { get; }

    public TaskTrackerException(string message, int? statusCode = null, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>HTTP client registration for tracker calls.</summary>
public static class TaskTrackerHttp
{
    /// <summary>Named <see cref="HttpClient"/> for tracker calls.</summary>
    public const string ClientName = "task-trackers";

    /// <summary>Per-request timeout of tracker calls.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    /// <summary>Largest tracker response read (bytes).</summary>
    public const int MaxResponseBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Registers the named client: timeout, no automatic redirects (credentials never follow a redirect), and the
    /// outbound address guard (<see cref="Heimdall.Backend.Api.Security.OutboundAddressGuard"/>, review r9 A-3): the
    /// request's host is checked before sending, and the connect callback connects only to a permitted address, so a
    /// tracker URL cannot reach loopback, link-local (cloud metadata) or private networks that the operator did not
    /// open in <c>TaskTrackers:AllowedPrivateNetworks</c>. The environment's <c>HTTP(S)_PROXY</c> is ignored (review
    /// r10 B-5): behind a proxy the connect check sees only the proxy. An operator who needs one names it in
    /// <see cref="ProxyKey"/>; the connect check then applies to the proxy, the pre-send check (which refuses names the
    /// backend cannot resolve) to the target, and the proxy itself must enforce the egress rules.
    /// </summary>
    public static IServiceCollection AddTaskTrackerHttpClient(this IServiceCollection services)
    {
        services.AddSingleton(sp => new TaskTrackerProxy(ProxyFromConfiguration(sp.GetRequiredService<IConfiguration>())));
        services.AddSingleton(sp => Heimdall.Backend.Api.Security.OutboundAddressGuard.FromConfiguration(sp.GetRequiredService<IConfiguration>()));
        services.AddHttpClient(ClientName, client =>
        {
            client.Timeout = Timeout;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Heimdall-TaskSync/1.0");
            client.MaxResponseContentBufferSize = MaxResponseBytes;
        })
        .ConfigurePrimaryHttpMessageHandler(sp => GuardedHandler(
            sp.GetRequiredService<Heimdall.Backend.Api.Security.OutboundAddressGuard>(),
            sp.GetRequiredService<TaskTrackerProxy>().Proxy))
        .AddHttpMessageHandler(sp => new OutboundTargetCheckHandler(sp.GetRequiredService<Heimdall.Backend.Api.Security.OutboundAddressGuard>()));
        return services;
    }

    /// <summary>Configuration key of the explicit forward proxy for tracker calls (an absolute http URL; empty: none).</summary>
    public const string ProxyKey = "TaskTrackers:Proxy";

    /// <summary>The proxy of <see cref="ProxyKey"/>, or null; a value that is not an absolute http(s) URL stops the start-up.</summary>
    public static Uri? ProxyFromConfiguration(IConfiguration configuration)
    {
        var value = configuration[ProxyKey];
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException($"{ProxyKey}: '{value}' is not an absolute http(s) URL.");
        }
        return uri;
    }

    /// <summary>The configured tracker proxy (null: direct connections).</summary>
    public sealed record TaskTrackerProxy(Uri? Proxy);

    /// <summary>
    /// The primary handler of tracker calls: no redirects, connections only to addresses <paramref name="guard"/>
    /// permits, and no proxy unless <paramref name="proxy"/> names one (the environment's proxy variables are ignored).
    /// </summary>
    public static SocketsHttpHandler GuardedHandler(Heimdall.Backend.Api.Security.OutboundAddressGuard guard, Uri? proxy = null)
        => new()
        {
            AllowAutoRedirect = false,
            ConnectCallback = guard.ConnectAsync,
            UseProxy = proxy is not null,
            Proxy = proxy is null ? null : new WebProxy(proxy),
        };

    /// <summary>Refuses a request whose host resolves to an address the guard does not permit, before anything is sent.</summary>
    public sealed class OutboundTargetCheckHandler(Heimdall.Backend.Api.Security.OutboundAddressGuard guard) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (await guard.CheckUrlAsync(request.RequestUri?.ToString(), cancellationToken) is { } refusal) throw new HttpRequestException(refusal);
            return await base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The connection's base URL without a trailing slash; throws when it is not an absolute http(s) URL.</summary>
    public static string BaseUrlOf(TaskTrackerConnection connection)
    {
        if (!TryNormalizeBaseUrl(connection.BaseUrl, out var normalized))
        {
            throw new TaskTrackerException($"Connection '{connection.Name}' has no valid base URL.");
        }
        return normalized;
    }

    /// <summary>An absolute http(s) URL without query, fragment or trailing slash.</summary>
    public static bool TryNormalizeBaseUrl(string? value, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment) || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        normalized = uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        return true;
    }

    /// <summary>Reads a JSON body (bounded), or throws <see cref="TaskTrackerException"/>.</summary>
    public static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response, string tracker, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await JsonDocument.ParseAsync(stream, default, cancellationToken);
        }
        catch (JsonException ex)
        {
            throw new TaskTrackerException($"{tracker} answered with a body that is not JSON.", (int)response.StatusCode, ex);
        }
    }

    /// <summary>Sends a request, mapping timeouts and network errors to <see cref="TaskTrackerException"/>.</summary>
    public static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, string tracker, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TaskTrackerException($"{tracker} did not answer within {Timeout.TotalSeconds:0} s.", null, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new TaskTrackerException($"{tracker} could not be reached: {ex.Message}", null, ex);
        }
    }

    /// <summary>A refusal message for a non-success answer (401/403: credentials, others: status code).</summary>
    public static TaskTrackerException Refusal(HttpResponseMessage response, string tracker)
    {
        int status = (int)response.StatusCode;
        if (status is 401 or 403)
        {
            return new TaskTrackerException($"{tracker} refused the credentials ({status}).", status);
        }
        if (status is >= 300 and < 400)
        {
            return new TaskTrackerException($"{tracker} answered with a redirect ({status}); check the base URL.", status);
        }
        return new TaskTrackerException($"{tracker} answered {status} {response.ReasonPhrase}.", status);
    }
}
