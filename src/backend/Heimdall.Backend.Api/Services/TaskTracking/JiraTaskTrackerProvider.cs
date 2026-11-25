using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// Jira Cloud (REST v3, e-mail + API token as basic auth) and Jira Data Center / Server (REST v2, personal access
/// token as bearer; with a user name, basic auth). Status: <c>fields.status.statusCategory.key</c>
/// (<c>new</c> / <c>indeterminate</c> / <c>done</c>) maps to ToDo / InProgress / Done; the status name is kept for display.
/// </summary>
public sealed partial class JiraTaskTrackerProvider : ITaskTrackerProvider
{
    private const string Tracker = "Jira";
    private readonly IHttpClientFactory _httpClientFactory;

    public JiraTaskTrackerProvider(IHttpClientFactory httpClientFactory)
    {
        _httpClientFactory = httpClientFactory;
    }

    public string Provider => TaskTrackerProviders.Jira;
    public bool CanCreate => true;

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*-\d+$")]
    private static partial Regex IssueKeyPattern();

    [GeneratedRegex(@"(?:/browse/|[?&]selectedIssue=)([A-Za-z][A-Za-z0-9_]*-\d+)")]
    private static partial Regex IssueUrlPattern();

    public string? ParseKey(TaskTrackerConnection? connection, string keyOrUrl)
    {
        var value = (keyOrUrl ?? string.Empty).Trim();
        if (IssueKeyPattern().IsMatch(value)) return value.ToUpperInvariant();
        var match = IssueUrlPattern().Match(value);
        return match.Success ? match.Groups[1].Value.ToUpperInvariant() : null;
    }

    /// <summary>REST API version of the connection: 3 for Cloud, 2 for Data Center / Server.</summary>
    public static string ApiVersion(TaskTrackerConnection connection)
        => string.Equals(connection.Deployment, JiraDeployments.DataCenter, StringComparison.OrdinalIgnoreCase) ? "2" : "3";

    public async Task<ExternalTaskSnapshot?> GetTaskAsync(TaskTrackerConnection? connection, string key, CancellationToken cancellationToken = default)
    {
        var conn = Require(connection);
        var baseUrl = TaskTrackerHttp.BaseUrlOf(conn);
        using var request = Authorized(conn, HttpMethod.Get,
            $"{baseUrl}/rest/api/{ApiVersion(conn)}/issue/{Uri.EscapeDataString(key)}?fields=status,summary,assignee");
        using var response = await TaskTrackerHttp.SendAsync(Client(), request, Tracker, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        if (!response.IsSuccessStatusCode) throw TaskTrackerHttp.Refusal(response, Tracker);
        using var doc = await TaskTrackerHttp.ReadJsonAsync(response, Tracker, cancellationToken);
        return ParseIssue(baseUrl, doc.RootElement) ?? throw new TaskTrackerException("Jira answered without an issue key.");
    }

    public async Task<ExternalTaskSnapshot> CreateTaskAsync(TaskTrackerConnection? connection, NewExternalTask task, CancellationToken cancellationToken = default)
    {
        var conn = Require(connection);
        var baseUrl = TaskTrackerHttp.BaseUrlOf(conn);
        var project = string.IsNullOrWhiteSpace(task.ProjectKey) ? conn.DefaultProjectKey : task.ProjectKey;
        if (string.IsNullOrWhiteSpace(project))
        {
            throw new TaskTrackerException("No Jira project key: set one on the connection or in the request.");
        }
        var issueType = string.IsNullOrWhiteSpace(task.IssueType) ? (string.IsNullOrWhiteSpace(conn.DefaultIssueType) ? "Task" : conn.DefaultIssueType) : task.IssueType;
        var version = ApiVersion(conn);

        var fields = new JsonObject
        {
            ["project"] = new JsonObject { ["key"] = project.Trim() },
            ["summary"] = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(task.Title, 250),
            ["issuetype"] = new JsonObject { ["name"] = issueType!.Trim() }
        };
        if (!string.IsNullOrWhiteSpace(task.Description))
        {
            // v3 takes Atlassian Document Format, v2 plain (wiki) text.
            fields["description"] = version == "3" ? AdfParagraphs(task.Description) : task.Description;
        }
        if (task.DueAt is { } due)
        {
            fields["duedate"] = due.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        }

        using var request = Authorized(conn, HttpMethod.Post, $"{baseUrl}/rest/api/{version}/issue");
        request.Content = new StringContent(new JsonObject { ["fields"] = fields }.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await TaskTrackerHttp.SendAsync(Client(), request, Tracker, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = await ErrorDetailAsync(response, cancellationToken);
            var refusal = TaskTrackerHttp.Refusal(response, Tracker);
            throw detail == null ? refusal : new TaskTrackerException($"{refusal.Message} {detail}", refusal.StatusCode);
        }
        using var created = await TaskTrackerHttp.ReadJsonAsync(response, Tracker, cancellationToken);
        var key = created.RootElement.TryGetProperty("key", out var k) ? k.GetString() : null;
        var id = created.RootElement.TryGetProperty("id", out var i) ? i.GetString() : null;
        if (string.IsNullOrEmpty(key)) throw new TaskTrackerException("Jira created the issue but answered without its key.");

        try
        {
            var read = await GetTaskAsync(conn, key, cancellationToken);
            if (read != null) return read;
        }
        catch (TaskTrackerException)
        {
            // The issue exists; its status is read again by the next sync.
        }
        return new ExternalTaskSnapshot(key, id, task.Title, null, TaskStatusCategories.Unknown, null, $"{baseUrl}/browse/{key}");
    }

    public async Task<string> TestAsync(TaskTrackerConnection connection, CancellationToken cancellationToken = default)
    {
        var baseUrl = TaskTrackerHttp.BaseUrlOf(connection);
        using var request = Authorized(connection, HttpMethod.Get, $"{baseUrl}/rest/api/{ApiVersion(connection)}/myself");
        using var response = await TaskTrackerHttp.SendAsync(Client(), request, Tracker, cancellationToken);
        if (!response.IsSuccessStatusCode) throw TaskTrackerHttp.Refusal(response, Tracker);
        using var doc = await TaskTrackerHttp.ReadJsonAsync(response, Tracker, cancellationToken);
        var name = doc.RootElement.TryGetProperty("displayName", out var n) ? n.GetString() : null;
        return $"Connected to Jira as {name ?? "an unnamed account"}.";
    }

    public IReadOnlyList<ExternalTaskSnapshot> ParseWebhook(TaskTrackerConnection connection, JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object || !payload.TryGetProperty("issue", out var issue)) return Array.Empty<ExternalTaskSnapshot>();
        var baseUrl = TaskTrackerHttp.TryNormalizeBaseUrl(connection.BaseUrl, out var b) ? b : string.Empty;
        var snapshot = ParseIssue(baseUrl, issue);
        if (snapshot == null) return Array.Empty<ExternalTaskSnapshot>();
        var evt = payload.TryGetProperty("webhookEvent", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        if (string.Equals(evt, "jira:issue_deleted", StringComparison.OrdinalIgnoreCase))
        {
            snapshot = snapshot with { Status = "Deleted", StatusCategory = TaskStatusCategories.Unknown };
        }
        return new[] { snapshot };
    }

    /// <summary>Maps Jira's <c>statusCategory.key</c> (new / indeterminate / done) to <see cref="TaskStatusCategories"/>.</summary>
    public static string MapStatusCategory(string? categoryKey) => categoryKey?.Trim().ToLowerInvariant() switch
    {
        "done" => TaskStatusCategories.Done,
        "indeterminate" => TaskStatusCategories.InProgress,
        "new" => TaskStatusCategories.ToDo,
        _ => TaskStatusCategories.Unknown
    };

    /// <summary>An issue object (REST answer or webhook <c>issue</c>) as a snapshot; null without a key.</summary>
    public static ExternalTaskSnapshot? ParseIssue(string baseUrl, JsonElement issue)
    {
        if (issue.ValueKind != JsonValueKind.Object) return null;
        var key = Str(issue, "key");
        if (string.IsNullOrEmpty(key)) return null;
        var id = Str(issue, "id");
        string? title = null, status = null, category = null, assignee = null;
        if (issue.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
        {
            title = Str(fields, "summary");
            if (fields.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.Object)
            {
                status = Str(s, "name");
                if (s.TryGetProperty("statusCategory", out var c) && c.ValueKind == JsonValueKind.Object) category = Str(c, "key");
            }
            if (fields.TryGetProperty("assignee", out var a) && a.ValueKind == JsonValueKind.Object)
            {
                assignee = Str(a, "displayName") ?? Str(a, "name") ?? Str(a, "emailAddress");
            }
        }
        var url = string.IsNullOrEmpty(baseUrl) ? null : $"{baseUrl}/browse/{key}";
        return new ExternalTaskSnapshot(key, id, title, status, MapStatusCategory(category), assignee, url);
    }

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) ? v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null
        } : null;

    private static JsonObject AdfParagraphs(string text)
    {
        var content = new JsonArray();
        foreach (var paragraph in text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            content.Add(new JsonObject
            {
                ["type"] = "paragraph",
                ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = paragraph } }
            });
        }
        return new JsonObject { ["type"] = "doc", ["version"] = 1, ["content"] = content };
    }

    private static async Task<string?> ErrorDetailAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var doc = await TaskTrackerHttp.ReadJsonAsync(response, Tracker, cancellationToken);
            var parts = new List<string>();
            if (doc.RootElement.TryGetProperty("errorMessages", out var messages) && messages.ValueKind == JsonValueKind.Array)
            {
                parts.AddRange(messages.EnumerateArray().Where(m => m.ValueKind == JsonValueKind.String).Select(m => m.GetString()!));
            }
            if (doc.RootElement.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                parts.AddRange(errors.EnumerateObject().Select(p => $"{p.Name}: {p.Value}"));
            }
            return parts.Count == 0 ? null : string.Join("; ", parts);
        }
        catch (TaskTrackerException)
        {
            return null;
        }
    }

    private static TaskTrackerConnection Require(TaskTrackerConnection? connection)
        => connection ?? throw new TaskTrackerException("A Jira link needs a connection.");

    private HttpClient Client() => _httpClientFactory.CreateClient(TaskTrackerHttp.ClientName);

    /// <summary>A request with the connection's credentials: Cloud basic (e-mail:token), Data Center bearer PAT.</summary>
    public static HttpRequestMessage Authorized(TaskTrackerConnection connection, HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        if (string.IsNullOrEmpty(connection.ApiToken)) return request;
        bool cloud = ApiVersion(connection) == "3";
        if (cloud || !string.IsNullOrWhiteSpace(connection.Username))
        {
            var raw = Encoding.UTF8.GetBytes($"{connection.Username}:{connection.ApiToken}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(raw));
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", connection.ApiToken);
        }
        return request;
    }
}
