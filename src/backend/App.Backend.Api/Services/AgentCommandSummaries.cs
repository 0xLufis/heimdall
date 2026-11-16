namespace App.Backend.Api.Services;

using System;
using System.Security.Claims;
using System.Text.Json;
using App.Backend.Api.Dtos;
using App.Shared.Entities;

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

    /// <summary>The acting user's name (else id) for <see cref="QueuedAgentCommand.CreatedBy"/>; null when anonymous.</summary>
    public static string? Actor(ClaimsPrincipal? user)
    {
        var name = user?.FindFirst(ClaimTypes.Name)?.Value ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name.Length <= 255 ? name : name[..255];
    }

    /// <summary>
    /// <c>queued</c>: not yet fetched and not expired. <c>delivered</c>: handed to the agent in a system-info
    /// response. <c>failed</c>: expired before the agent fetched it (dropped at the next report, or still
    /// waiting past its expiry). <c>completed</c> is never produced: agents do not acknowledge commands.
    /// </summary>
    public static string StatusOf(QueuedAgentCommand command, DateTimeOffset now)
    {
        if (command.IsProcessed) return command.Result == QueuedAgentCommand.ExpiredResult ? Failed : Delivered;
        return command.ExpiresAt is { } expiresAt && expiresAt <= now ? Failed : Queued;
    }

    public static AgentCommandListItemDto ToListItem(QueuedAgentCommand command, DateTimeOffset now)
    {
        var status = StatusOf(command, now);
        return new AgentCommandListItemDto
        {
            Id = command.Id,
            Type = command.Type,
            Status = status,
            CreatedAt = command.CreatedAt.UtcDateTime,
            CreatedBy = command.CreatedBy,
            DeliveredAt = status == Delivered ? command.DeliveredAt?.UtcDateTime : null,
            CompletedAt = null,
            Result = status == Failed ? QueuedAgentCommand.ExpiredResult : null,
            Summary = Summarize(command)
        };
    }

    /// <summary>A short description from the type and whitelisted, non-secret payload fields.</summary>
    public static string Summarize(QueuedAgentCommand command)
    {
        var summary = command.Type switch
        {
            "UPDATE_CONFIG" => UpdateConfig(command.Payload),
            "FILE_CHECK" => string.IsNullOrWhiteSpace(command.Payload) ? "Check a file" : $"Check file {command.Payload.Trim()}",
            "PLUGIN_CONTROL" => PluginControl(command.Payload),
            "INSTALL_PLUGIN" => Named("Install plugin", command.Payload),
            "UNINSTALL_PLUGIN" => Named("Uninstall plugin", command.Payload),
            "EXECUTE_PLUGIN" => Named("Run plugin", command.Payload),
            "SET_MASTER_POLICY" => command.Payload.StartsWith(Pki.TrustBundleDistributor.PayloadPrefix, StringComparison.Ordinal)
                ? "Update the trust bundle"
                : "Set the master policy",
            "TRIGGER_DIAGNOSTIC_SNAPSHOT" => "Capture a diagnostic snapshot",
            "EXECUTE_DIAGNOSTIC" => "Run a diagnostic",
            _ => Humanize(command.Type)
        };
        return summary.Length <= MaxSummaryLength ? summary : summary[..(MaxSummaryLength - 1)] + "…";
    }

    private static string UpdateConfig(string payload)
    {
        var count = 0;
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var _ in doc.RootElement.EnumerateObject()) count++;
            }
        }
        catch (JsonException)
        {
            // Not JSON: describe the command by its type alone.
        }
        return count switch { 0 => "Update the agent configuration", 1 => "Update the agent configuration (1 setting)", _ => $"Update the agent configuration ({count} settings)" };
    }

    private static string PluginControl(string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            var plugin = Text(doc.RootElement, "pluginId");
            var operation = Text(doc.RootElement, "operation");
            if (plugin == null || operation == null) return "Control a plugin";
            // Only the action's name: its arguments and a configure's settings stay out.
            var action = operation == App.Contracts.Plugins.PluginControlOperations.Action ? Text(doc.RootElement, "actionName") : null;
            return action == null ? $"Plugin {plugin}: {operation}" : $"Plugin {plugin}: action {action}";
        }
        catch (JsonException)
        {
            return "Control a plugin";
        }
    }

    private static string Named(string verb, string payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(payload);
            // INSTALL_PLUGIN carries a whole PluginPackageBundle: the id and version sit in its manifest.
            var source = Object(doc.RootElement, "manifest") ?? doc.RootElement;
            var plugin = Text(source, "pluginId") ?? Text(source, "id");
            var version = Text(source, "version");
            if (plugin == null) return verb.Replace("plugin", "a plugin", StringComparison.Ordinal);
            return version == null ? $"{verb} {plugin}" : $"{verb} {plugin} {version}";
        }
        catch (JsonException)
        {
            return verb.Replace("plugin", "a plugin", StringComparison.Ordinal);
        }
    }

    /// <summary>A short top-level string property (name matched without case); null when absent, not a string or long.</summary>
    private static string? Text(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) || property.Value.ValueKind != JsonValueKind.String) continue;
            var value = property.Value.GetString()?.Trim();
            return string.IsNullOrEmpty(value) || value.Length > 100 ? null : value;
        }
        return null;
    }

    /// <summary>A top-level object property (name matched without case); null when absent or not an object.</summary>
    private static JsonElement? Object(JsonElement root, string name)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase) && property.Value.ValueKind == JsonValueKind.Object) return property.Value;
        }
        return null;
    }

    private static string Humanize(string type)
    {
        if (string.IsNullOrWhiteSpace(type)) return "Command";
        var words = type.Trim().Replace('_', ' ').ToLowerInvariant();
        return char.ToUpperInvariant(words[0]) + words[1..];
    }
}
