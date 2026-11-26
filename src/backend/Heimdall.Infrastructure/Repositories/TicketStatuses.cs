namespace Heimdall.Infrastructure.Repositories;

/// <summary>The five canonical ticket statuses (<see cref="Heimdall.Shared.Entities.MaintenanceTicket.Status"/>).</summary>
public static class TicketStatuses
{
    public const string Open = "Open";
    public const string InProgress = "InProgress";
    public const string Pending = "Pending";
    public const string Resolved = "Resolved";
    public const string Closed = "Closed";

    /// <summary>All canonical statuses, in lifecycle order.</summary>
    public static readonly IReadOnlyList<string> All = [Open, InProgress, Pending, Resolved, Closed];

    /// <summary>The canonical spelling of <paramref name="status"/> (case-insensitive, trimmed), or null when it is not a ticket status.</summary>
    public static string? Canonical(string? status)
    {
        var trimmed = status?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : All.FirstOrDefault(s => string.Equals(s, trimmed, StringComparison.OrdinalIgnoreCase));
    }
}
