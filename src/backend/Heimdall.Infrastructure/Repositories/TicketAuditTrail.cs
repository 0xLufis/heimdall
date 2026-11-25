namespace Heimdall.Infrastructure.Repositories;

using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using Heimdall.Shared.Entities;

/// <summary>
/// Writes a ticket's change history (<see cref="MaintenanceTicket.ChangeHistory"/>, a JSON array) and
/// its transition comments, so every path that changes a ticket through the backend records them,
/// not only the BFF. Entry shape matches the BFF's <c>changeHistory</c> items:
/// <c>{ id, timestamp, changedBy, field, oldValue, newValue, note }</c>.
/// </summary>
public static class TicketAuditTrail
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    /// <summary>Appends one change entry to the ticket's history (a damaged history is kept and a new array started).</summary>
    public static void AppendChange(MaintenanceTicket ticket, string changedBy, string field, string? oldValue, string? newValue, string note, DateTimeOffset timestamp)
    {
        JsonArray history;
        try
        {
            history = string.IsNullOrWhiteSpace(ticket.ChangeHistory)
                ? new JsonArray()
                : JsonNode.Parse(ticket.ChangeHistory) as JsonArray ?? new JsonArray();
        }
        catch (JsonException)
        {
            history = new JsonArray { new JsonObject { ["field"] = "changeHistory", ["note"] = "unreadable earlier history", ["raw"] = ticket.ChangeHistory } };
        }

        history.Add(new JsonObject
        {
            ["id"] = Guid.NewGuid().ToString(),
            ["timestamp"] = timestamp.ToString("O"),
            ["changedBy"] = changedBy,
            ["field"] = field,
            ["oldValue"] = oldValue,
            ["newValue"] = newValue,
            ["note"] = note
        });
        ticket.ChangeHistory = history.ToJsonString(SerializerOptions);
    }

    /// <summary>A transition comment for the ticket (added by the caller to the context).</summary>
    public static TicketComment Comment(MaintenanceTicket ticket, string author, string content, DateTimeOffset timestamp)
        => new()
        {
            Id = Guid.NewGuid(),
            MaintenanceTicketId = ticket.Id,
            Author = Truncate(author, 255),
            Content = content,
            CreatedAt = timestamp
        };

    private static string Truncate(string value, int max) => Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value, max);
}
