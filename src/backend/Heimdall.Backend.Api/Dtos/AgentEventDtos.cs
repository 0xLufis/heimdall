namespace Heimdall.Backend.Api.Dtos;

using System.Text.Json;
using Heimdall.Shared.Entities;

/// <summary>One stored agent event (<c>GET api/v1/ClientPc/{id}/agent-events</c>).</summary>
public sealed class StoredAgentEventDto
{
    public Guid Id { get; set; }
    public Guid ClientPcId { get; set; }
    public string Source { get; set; } = string.Empty;
    public string Level { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    /// <summary>UTC time of the event (a lifecycle last will: when it was delivered).</summary>
    public DateTime Timestamp { get; set; }
    public string? EventId { get; set; }
    public string? Phase { get; set; }
    public string? SessionId { get; set; }
    /// <summary>The event's JSON payload as an object (lifecycle: previous run, stop reason, versions); null when none.</summary>
    public JsonElement? Payload { get; set; }

    public static StoredAgentEventDto From(AgentEvent e) => new()
    {
        Id = e.Id,
        ClientPcId = e.ClientPcId,
        Source = e.Source,
        Level = e.Level,
        Message = e.Message,
        Timestamp = DateTime.SpecifyKind(e.Timestamp, DateTimeKind.Utc),
        EventId = e.EventId,
        Phase = e.Phase,
        SessionId = e.SessionId,
        Payload = Parse(e.PayloadJson)
    };

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
