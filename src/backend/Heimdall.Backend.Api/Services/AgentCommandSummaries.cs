namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Entities;

/// <summary>
/// The list view of a <see cref="QueuedAgentCommand"/>: its status word and a short description. Payloads
/// and signatures never leave the backend through it (a payload can hold secrets, e.g. the kiosk token of a
/// <c>PLUGIN_CONTROL</c> configure); the description uses the command type and, per type, named non-secret
/// payload fields only (plugin id and version, operation, action name, the checked file path, the number of settings).
/// </summary>
public static class AgentCommandSummaries
{
    public const string Queued = "queued";
    public const string Delivered = "delivered";
    public const string Completed = "completed";
    public const string Failed = "failed";

    private const int MaxSummaryLength = 160;

    /// <summary>
    /// Characters of a payload the command list reads (cut in SQL): enough for every summary field, so a list of
    /// <c>INSTALL_PLUGIN</c> commands never loads whole plugin bundles. A longer payload is summarised from this prefix.
    /// </summary>
    public const int SummaryPayloadLength = 8192;

    /// <summary>A payload longer than this is replaced by <see cref="PrunedPayload"/> once its command left the queue.</summary>
    public const int PruneThreshold = 4096;

    /// <summary>Property of a pruned payload's stub: <c>{"$pruned":{"summary":..., "length":..., "sha256":...}}</c>.</summary>
    public const string PrunedKey = "$pruned";

    /// <summary>One row of the command list as the database returns it: the payload only as its first <see cref="SummaryPayloadLength"/> characters.</summary>
    public sealed record ListRow(Guid Id, string Type, DateTimeOffset CreatedAt, string? CreatedBy, bool IsProcessed,
        DateTimeOffset? ExpiresAt, DateTimeOffset? DeliveredAt, string? Result, string PayloadHead, bool PayloadTruncated);

    /// <summary>The acting user's name (else id) for <see cref="QueuedAgentCommand.CreatedBy"/>; null when anonymous.</summary>
    public static string? Actor(ClaimsPrincipal? user)
    {
        var name = user?.FindFirst(ClaimTypes.Name)?.Value ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(name, 255);
    }

    /// <summary>
    /// <c>queued</c>: not yet fetched and not expired. <c>delivered</c>: handed to the agent in a system-info
    /// response, no outcome reported (yet, or by an agent too old to report one). <c>completed</c>: the agent reported
    /// it executed. <c>failed</c>: expired before the agent fetched it (dropped at the next report, or still waiting
    /// past its expiry; result <c>expired</c>), or the agent reported it failed or rejected (result: its reason).
    /// </summary>
    public static string StatusOf(QueuedAgentCommand command, DateTimeOffset now) =>
        StatusOf(command.IsProcessed, command.Result, command.ExpiresAt, now);

    private static string StatusOf(bool isProcessed, string? result, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        if (isProcessed)
        {
            if (result == QueuedAgentCommand.ExpiredResult || result?.StartsWith(QueuedAgentCommand.FailedResultPrefix, StringComparison.Ordinal) == true) return Failed;
            return result?.StartsWith(QueuedAgentCommand.CompletedResultPrefix, StringComparison.Ordinal) == true ? Completed : Delivered;
        }
        return expiresAt is { } expiry && expiry <= now ? Failed : Queued;
    }

    /// <summary>The list's result text: <c>expired</c>, the agent's reported message, or null.</summary>
    private static string? ResultOf(string status, string? result) => status switch
    {
        Failed when result?.StartsWith(QueuedAgentCommand.FailedResultPrefix, StringComparison.Ordinal) == true => result[QueuedAgentCommand.FailedResultPrefix.Length..],
        Failed => QueuedAgentCommand.ExpiredResult,
        Completed => result![QueuedAgentCommand.CompletedResultPrefix.Length..],
        _ => null
    };

    public static AgentCommandListItemDto ToListItem(QueuedAgentCommand command, DateTimeOffset now) =>
        ToListItem(new ListRow(command.Id, command.Type, command.CreatedAt, command.CreatedBy, command.IsProcessed, command.ExpiresAt,
            command.DeliveredAt, command.Result, command.Payload, PayloadTruncated: false), now);

    public static AgentCommandListItemDto ToListItem(ListRow row, DateTimeOffset now)
    {
        var status = StatusOf(row.IsProcessed, row.Result, row.ExpiresAt, now);
        return new AgentCommandListItemDto
        {
            Id = row.Id,
            Type = row.Type,
            Status = status,
            CreatedAt = row.CreatedAt.UtcDateTime,
            CreatedBy = row.CreatedBy,
            DeliveredAt = row.IsProcessed ? row.DeliveredAt?.UtcDateTime : null,
            CompletedAt = null,
            Result = ResultOf(status, row.Result),
            Summary = Summarize(row.Type, row.PayloadHead, row.PayloadTruncated)
        };
    }

    /// <summary>A short description from the type and whitelisted, non-secret payload fields.</summary>
    public static string Summarize(QueuedAgentCommand command) => Summarize(command.Type, command.Payload, truncated: false);

    /// <summary>
    /// As <see cref="Summarize(QueuedAgentCommand)"/> from the payload or, <paramref name="truncated"/>, only its first
    /// characters (the fields a summary names sit at the start of every payload); a pruned payload brings its own summary.
    /// </summary>
    public static string Summarize(string type, string? payload, bool truncated)
    {
        payload ??= string.Empty;
        if (PrunedSummary(payload) is { } kept) return kept;
        var summary = type switch
        {
            "UPDATE_CONFIG" => UpdateConfig(new PayloadFields(payload, truncated)),
            "FILE_CHECK" => string.IsNullOrWhiteSpace(payload) ? "Check a file" : $"Check file {payload.Trim()}",
            "PLUGIN_CONTROL" => PluginControl(new PayloadFields(payload, truncated)),
            "INSTALL_PLUGIN" => Named("Install plugin", new PayloadFields(payload, truncated)),
            "UNINSTALL_PLUGIN" => Named("Uninstall plugin", new PayloadFields(payload, truncated)),
            "EXECUTE_PLUGIN" => Named("Run plugin", new PayloadFields(payload, truncated)),
            "SET_MASTER_POLICY" => payload.StartsWith(Pki.TrustBundleDistributor.PayloadPrefix, StringComparison.Ordinal)
                ? "Update the trust bundle"
                : "Set the master policy",
            "TRIGGER_DIAGNOSTIC_SNAPSHOT" => "Capture a diagnostic snapshot",
            "EXECUTE_DIAGNOSTIC" => "Run a diagnostic",
            _ => Humanize(type)
        };
        return summary.Length <= MaxSummaryLength ? summary : summary[..(MaxSummaryLength - 1)] + "…";
    }

    /// <summary>
    /// Replaces the payload of a command that left the queue (delivered or dropped as expired) with a small stub when it
    /// is longer than <see cref="PruneThreshold"/>: an <c>INSTALL_PLUGIN</c> row otherwise keeps a whole plugin bundle per
    /// client PC for good. The stub keeps the list summary and the original payload's length and SHA-256. The agent
    /// verified the payload it received; a processed command is never sent again. Returns whether it pruned.
    /// </summary>
    public static bool PrunePayload(QueuedAgentCommand command)
    {
        if (!command.IsProcessed || command.Payload.Length <= PruneThreshold || PrunedSummary(command.Payload) != null) return false;
        var stub = new Dictionary<string, object>
        {
            [PrunedKey] = new Dictionary<string, object>
            {
                ["summary"] = Summarize(command),
                ["length"] = command.Payload.Length,
                ["sha256"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(command.Payload))).ToLowerInvariant()
            }
        };
        command.Payload = JsonSerializer.Serialize(stub);
        return true;
    }

    /// <summary>The summary a pruned payload keeps; null for any other payload.</summary>
    private static string? PrunedSummary(string payload)
    {
        if (!payload.StartsWith("{\"" + PrunedKey + "\"", StringComparison.Ordinal)) return null;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty(PrunedKey, out var pruned) && pruned.ValueKind == JsonValueKind.Object &&
                   pruned.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.String
                ? summary.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string UpdateConfig(PayloadFields fields) =>
        // A cut payload: the number of settings is not known.
        fields.TopLevelCount switch
        {
            null or 0 => "Update the agent configuration",
            1 => "Update the agent configuration (1 setting)",
            var count => $"Update the agent configuration ({count} settings)"
        };

    private static string PluginControl(PayloadFields fields)
    {
        var plugin = fields.Text("pluginId");
        var operation = fields.Text("operation");
        if (plugin == null || operation == null) return "Control a plugin";
        // Only the action's name: its arguments and a configure's settings stay out.
        var action = operation == Heimdall.Contracts.Plugins.PluginControlOperations.Action ? fields.Text("actionName") : null;
        return action == null ? $"Plugin {plugin}: {operation}" : $"Plugin {plugin}: action {action}";
    }

    private static string Named(string verb, PayloadFields fields)
    {
        // INSTALL_PLUGIN carries a whole PluginPackageBundle: the id and version sit in its manifest (its first property).
        var plugin = fields.Text("pluginId", inManifest: true) ?? fields.Text("id", inManifest: true) ?? fields.Text("pluginId") ?? fields.Text("id");
        var version = fields.Text("version", inManifest: true) ?? fields.Text("version");
        if (plugin == null) return verb.Replace("plugin", "a plugin", StringComparison.Ordinal);
        return version == null ? $"{verb} {plugin}" : $"{verb} {plugin} {version}";
    }

    /// <summary>
    /// The short string properties of a JSON object payload, at the top level and inside its <c>manifest</c> object (names
    /// matched without case), read token by token so a payload cut after its first characters still yields the fields
    /// read so far. Strings longer than 100 characters are ignored.
    /// </summary>
    private sealed class PayloadFields
    {
        private readonly Dictionary<string, string> _topLevel = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> _manifest = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>The number of top-level properties; null when the payload is cut or not a JSON object.</summary>
        public int? TopLevelCount { get; }

        public PayloadFields(string payload, bool truncated)
        {
            var count = 0;
            var complete = false;
            try
            {
                var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(payload), isFinalBlock: !truncated, state: default);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return;
                string? property = null;
                var inManifest = false;
                while (reader.Read())
                {
                    switch (reader.TokenType)
                    {
                        case JsonTokenType.PropertyName:
                            property = reader.GetString();
                            if (reader.CurrentDepth == 1) count++;
                            break;
                        case JsonTokenType.String when property != null && (reader.CurrentDepth == 1 || (inManifest && reader.CurrentDepth == 2)):
                            var value = reader.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(value) && value.Length <= 100) (inManifest ? _manifest : _topLevel).TryAdd(property, value);
                            property = null;
                            break;
                        case JsonTokenType.StartObject when reader.CurrentDepth == 1:
                            inManifest = string.Equals(property, "manifest", StringComparison.OrdinalIgnoreCase);
                            if (!inManifest && !reader.TrySkip()) return;
                            property = null;
                            break;
                        case JsonTokenType.StartObject or JsonTokenType.StartArray:
                            if (!reader.TrySkip()) return;
                            property = null;
                            break;
                        case JsonTokenType.EndObject when reader.CurrentDepth == 1:
                            inManifest = false;
                            break;
                        case JsonTokenType.EndObject when reader.CurrentDepth == 0:
                            complete = true;
                            break;
                        default:
                            property = null;
                            break;
                    }
                }
            }
            catch (JsonException)
            {
                // Not JSON: keep what was read.
            }
            TopLevelCount = complete && !truncated ? count : null;
        }

        public string? Text(string name, bool inManifest = false) =>
            (inManifest ? _manifest : _topLevel).TryGetValue(name, out var value) ? value : null;
    }

    private static string Humanize(string type)
    {
        if (string.IsNullOrWhiteSpace(type)) return "Command";
        var words = type.Trim().Replace('_', ' ').ToLowerInvariant();
        return char.ToUpperInvariant(words[0]) + words[1..];
    }
}
