namespace Heimdall.Backend.Api.Dtos;

using System;
using Heimdall.Shared.Entities;

/// <summary>A ticket comment (<c>ticket_comments</c>).</summary>
public sealed class TicketCommentDto
{
    public Guid Id { get; init; }
    public Guid TicketId { get; init; }
    public string Author { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }

    public static TicketCommentDto From(TicketComment c) => new()
    {
        Id = c.Id,
        TicketId = c.MaintenanceTicketId,
        Author = c.Author,
        Content = c.Content,
        CreatedAt = c.CreatedAt
    };
}

/// <summary>Body of <c>POST api/v1/tickets/{id}/comments</c>; the author is the signed-in caller.</summary>
public sealed class CreateTicketCommentDto
{
    /// <summary>Longest comment accepted.</summary>
    public const int MaxContentLength = 10_000;

    public string Content { get; set; } = string.Empty;
}

/// <summary>A machine service journal entry (<c>machine_service_logs</c>).</summary>
public sealed class MachineServiceLogDto
{
    public Guid Id { get; init; }
    public Guid MachineId { get; init; }
    public DateTimeOffset Timestamp { get; init; }
    public string Author { get; init; } = string.Empty;
    /// <summary>RoutineService, ShiftHandover, PartReplacement, Calibration, EmergencyRepair, Note.</summary>
    public string EntryType { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
    public string? Details { get; init; }
    public Guid? LinkedTicketId { get; init; }

    public static MachineServiceLogDto From(MachineServiceLog l) => new()
    {
        Id = l.Id,
        MachineId = l.MachineId,
        Timestamp = l.Timestamp,
        Author = l.Author,
        EntryType = l.EntryType,
        Summary = l.Summary,
        Details = l.Details,
        LinkedTicketId = l.LinkedTicketId
    };
}
