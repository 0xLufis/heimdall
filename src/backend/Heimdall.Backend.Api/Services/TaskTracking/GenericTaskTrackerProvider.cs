using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// Settings of a generic REST tracker (<see cref="TaskTrackerConnection.SettingsJson"/>). Templates take
/// <c>{baseUrl}</c> and <c>{key}</c>; paths are dot paths into the JSON answer (<c>fields.System.State</c>,
/// <c>assignees.0.login</c>; a property name may itself contain dots). Presets cover GitHub / GitLab issues,
/// Azure DevOps work items and YouTrack (docs/guide/TASK_TRACKER_INTEGRATION.md).
/// </summary>
public sealed class GenericTrackerSettings
{
    /// <summary>GET URL of one task, e.g. <c>{baseUrl}/repos/acme/line/issues/{key}</c>.</summary>
    public string? StatusUrlTemplate { get; set; }
    /// <summary>Browse URL shown to users; defaults to the status URL.</summary>
    public string? BrowseUrlTemplate { get; set; }
    /// <summary>Path of the status value (e.g. <c>state</c>).</summary>
    public string StatusPath { get; set; } = "status";
    public string? TitlePath { get; set; } = "title";
    public string? AssigneePath { get; set; }
    /// <summary>Path of the tracker-internal id (optional).</summary>
    public string? IdPath { get; set; }
    /// <summary>Status values meaning done (case-insensitive).</summary>
    public List<string> DoneValues { get; set; } = new() { "done", "closed", "resolved" };
    /// <summary>Status values meaning in progress (case-insensitive); any other known value is ToDo.</summary>
    public List<string> InProgressValues { get; set; } = new() { "in progress", "active", "doing" };
    /// <summary>Header carrying the token (default Authorization).</summary>
    public string? AuthHeader { get; set; }
    /// <summary>Scheme before the token: Bearer (default), Basic (base64 of user:token), Token, or empty for the bare token.</summary>
    public string? AuthScheme { get; set; }
    /// <summary>Regex with one group that extracts the key from a pasted URL (default: the last path segment).</summary>
    public string? KeyPattern { get; set; }
    /// <summary>Webhook: path of the task key in the payload (e.g. <c>issue.number</c>).</summary>
    public string? WebhookKeyPath { get; set; }
    /// <summary>Webhook: path of the status (when absent the task is re-read through the status URL).</summary>
    public string? WebhookStatusPath { get; set; }
    public string? WebhookTitlePath { get; set; }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    /// <summary>Parses the connection's settings; throws <see cref="TaskTrackerException"/> on invalid JSON.</summary>
    public static GenericTrackerSettings Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new GenericTrackerSettings();
        try
        {
            return JsonSerializer.Deserialize<GenericTrackerSettings>(json, Options) ?? new GenericTrackerSettings();
        }
        catch (JsonException ex)
        {
            throw new TaskTrackerException($"The connection settings are not valid JSON: {ex.Message}");
        }
    }
}

/// <summary>
/// A generic REST tracker: the status is read with a GET on a URL template and mapped by configurable done /
/// in-progress values; webhooks name the task (and optionally its status) through configurable paths. Read-only:
/// tasks are created in the tracker itself and linked by key or URL.
/// </summary>
public sealed class GenericTaskTrackerProvider : ITaskTrackerProvider
{
    private readonly IHttpClientFactory _httpClientFactory;

    public GenericTaskTrackerProvider(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public string Provider => TaskTrackerProviders.Generic;
    public bool CanCreate => false;

    public string? ParseKey(TaskTrackerConnection? connection, string keyOrUrl)
    {
        var value = (keyOrUrl ?? string.Empty).Trim();
        if (value.Length == 0 || value.Length > 255) return null;
        var settings = connection == null ? new GenericTrackerSettings() : GenericTrackerSettings.Parse(connection.SettingsJson);
        if (!string.IsNullOrWhiteSpace(settings.KeyPattern))
        {
            try
            {
                var match = Regex.Match(value, settings.KeyPattern, RegexOptions.None, TimeSpan.FromMilliseconds(200));
                if (match.Success) return match.Groups.Count > 1 ? match.Groups[1].Value : match.Value;
            }
            catch (Exception ex) when (ex is ArgumentException or RegexMatchTimeoutException)
            {
                return null;
            }
        }
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            var last = uri.AbsolutePath.TrimEnd('/').Split('/').LastOrDefault();
            return string.IsNullOrEmpty(last) ? null : Uri.UnescapeDataString(last);
        }
        return value.Any(char.IsWhiteSpace) ? null : value.TrimStart('#');
    }

    public async Task<ExternalTaskSnapshot?> GetTaskAsync(TaskTrackerConnection? connection, string key, CancellationToken cancellationToken = default)
    {
        var conn = connection ?? throw new TaskTrackerException("A generic tracker link needs a connection.");
        var settings = GenericTrackerSettings.Parse(conn.SettingsJson);
        var tracker = conn.Name;
        var url = Expand(settings.StatusUrlTemplate, conn, key)
                  ?? throw new TaskTrackerException($"Connection '{conn.Name}' has no status URL template.");
        using var request = Authorized(conn, settings, HttpMethod.Get, url);
        using var response = await TaskTrackerHttp.SendAsync(Client(), request, tracker, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw TaskTrackerHttp.Refusal(response, tracker);
        using var doc = await TaskTrackerHttp.ReadJsonAsync(response, tracker, cancellationToken);
        var root = doc.RootElement;
        var status = JsonPath.Text(root, settings.StatusPath);
        return new ExternalTaskSnapshot(
            key,
            JsonPath.Text(root, settings.IdPath),
            JsonPath.Text(root, settings.TitlePath),
            status,
            MapStatus(settings, status),
            JsonPath.Text(root, settings.AssigneePath),
            Expand(settings.BrowseUrlTemplate, conn, key) ?? url);
    }

    public Task<ExternalTaskSnapshot> CreateTaskAsync(TaskTrackerConnection? connection, NewExternalTask task, CancellationToken cancellationToken = default)
        => throw new NotSupportedException("Generic trackers are read-only: create the task in the tracker and link it by key or URL.");

    public async Task<string> TestAsync(TaskTrackerConnection connection, CancellationToken cancellationToken = default)
    {
        var settings = GenericTrackerSettings.Parse(connection.SettingsJson);
        if (string.IsNullOrWhiteSpace(settings.StatusUrlTemplate))
        {
            throw new TaskTrackerException("The status URL template is missing.");
        }
        if (!settings.StatusUrlTemplate.Contains("{key}", StringComparison.Ordinal))
        {
            throw new TaskTrackerException("The status URL template must contain {key}.");
        }
        _ = Expand(settings.StatusUrlTemplate, connection, "1");
        await Task.CompletedTask;
        return "Settings are valid; test with a task key to check the credentials.";
    }

    public IReadOnlyList<ExternalTaskSnapshot> ParseWebhook(TaskTrackerConnection connection, JsonElement payload)
    {
        var settings = GenericTrackerSettings.Parse(connection.SettingsJson);
        var key = JsonPath.Text(payload, settings.WebhookKeyPath ?? "key");
        if (string.IsNullOrWhiteSpace(key)) return Array.Empty<ExternalTaskSnapshot>();
        var status = string.IsNullOrWhiteSpace(settings.WebhookStatusPath) ? null : JsonPath.Text(payload, settings.WebhookStatusPath);
        var category = status == null ? TaskStatusCategories.Unknown : MapStatus(settings, status);
        string? url = null;
        try
        {
            url = Expand(settings.BrowseUrlTemplate ?? settings.StatusUrlTemplate, connection, key);
        }
        catch (TaskTrackerException)
        {
            // No usable base URL: the link keeps its URL.
        }
        return new[]
        {
            new ExternalTaskSnapshot(key, null, JsonPath.Text(payload, settings.WebhookTitlePath), status, category, null, url)
        };
    }

    /// <summary>Done / in-progress values first; another non-empty value is ToDo, no value Unknown.</summary>
    public static string MapStatus(GenericTrackerSettings settings, string? status)
    {
        if (string.IsNullOrWhiteSpace(status)) return TaskStatusCategories.Unknown;
        var value = status.Trim();
        if (settings.DoneValues.Any(v => string.Equals(v?.Trim(), value, StringComparison.OrdinalIgnoreCase))) return TaskStatusCategories.Done;
        if (settings.InProgressValues.Any(v => string.Equals(v?.Trim(), value, StringComparison.OrdinalIgnoreCase))) return TaskStatusCategories.InProgress;
        return TaskStatusCategories.ToDo;
    }

    private static string? Expand(string? template, TaskTrackerConnection connection, string key)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        var expanded = template.Replace("{key}", Uri.EscapeDataString(key), StringComparison.Ordinal);
        if (expanded.Contains("{baseUrl}", StringComparison.Ordinal))
        {
            expanded = expanded.Replace("{baseUrl}", TaskTrackerHttp.BaseUrlOf(connection), StringComparison.Ordinal);
        }
        if (!Uri.TryCreate(expanded, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new TaskTrackerException($"Connection '{connection.Name}': '{template}' does not give an absolute http(s) URL.");
        }
        return uri.ToString();
    }

    private static HttpRequestMessage Authorized(TaskTrackerConnection connection, GenericTrackerSettings settings, HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (string.IsNullOrEmpty(connection.ApiToken)) return request;
        var header = string.IsNullOrWhiteSpace(settings.AuthHeader) ? "Authorization" : settings.AuthHeader.Trim();
        var scheme = settings.AuthScheme == null ? "Bearer" : settings.AuthScheme.Trim();
        string value = scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase)
            ? "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{connection.Username}:{connection.ApiToken}"))
            : scheme.Length == 0 ? connection.ApiToken : $"{scheme} {connection.ApiToken}";
        request.Headers.TryAddWithoutValidation(header, value);
        return request;
    }

    private HttpClient Client() => _httpClientFactory.CreateClient(TaskTrackerHttp.ClientName);
}

/// <summary>Dot paths into JSON (a segment may be an array index; a property name may contain dots).</summary>
public static class JsonPath
{
    /// <summary>The value at <paramref name="path"/> as text (strings as-is, numbers and booleans raw); null when absent.</summary>
    public static string? Text(JsonElement root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var found = Find(root, path.Trim().Split('.'), 0);
        return found?.ValueKind switch
        {
            JsonValueKind.String => found.Value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => found.Value.GetRawText(),
            _ => null
        };
    }

    private static JsonElement? Find(JsonElement element, string[] segments, int index)
    {
        if (index >= segments.Length) return element;
        if (element.ValueKind == JsonValueKind.Array)
        {
            if (int.TryParse(segments[index], out var i) && i >= 0 && i < element.GetArrayLength())
            {
                return Find(element[i], segments, index + 1);
            }
            return null;
        }
        if (element.ValueKind != JsonValueKind.Object) return null;
        // Longest property name first: "fields.System.State" finds the property "System.State" under "fields".
        for (int end = segments.Length; end > index; end--)
        {
            var name = string.Join('.', segments, index, end - index);
            if (element.TryGetProperty(name, out var child))
            {
                var found = Find(child, segments, end);
                if (found != null) return found;
            }
        }
        return null;
    }
}
