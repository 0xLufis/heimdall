namespace App.Infrastructure.Repositories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The closure gate: a ticket may move to Closed only when every linked task that blocks closure
/// (<see cref="TicketTaskLink.BlocksClosure"/>) is done. One check for every close path (status change, entity
/// update, machine auto-close, kiosk retract, Lua scripts); only the audited platform-administrator force-close
/// bypasses it. Links are read without tenant filters, so a caller's scope can never hide a blocking task.
/// A task whose status is unknown (not synced yet, deleted in the tracker) blocks like an open one.
/// </summary>
public static class TicketClosureGate
{
    /// <summary>Blocking links of the ticket that are not done, oldest first.</summary>
    public static async Task<IReadOnlyList<TicketTaskLink>> OpenBlockingLinksAsync(AppDbContext db, Guid ticketId, CancellationToken cancellationToken = default)
        => await db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.MaintenanceTicketId == ticketId && l.BlocksClosure && l.StatusCategory != TaskStatusCategories.Done)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(cancellationToken);

    /// <summary>Throws <see cref="TicketClosureBlockedException"/> when blocking links are still open.</summary>
    public static async Task EnsureCanCloseAsync(AppDbContext db, Guid ticketId, CancellationToken cancellationToken = default)
    {
        var open = await OpenBlockingLinksAsync(db, ticketId, cancellationToken);
        if (open.Count > 0) throw new TicketClosureBlockedException(ticketId, open);
    }

    /// <summary>Whether <paramref name="status"/> is the Closed status (case-insensitive).</summary>
    public static bool IsClosed(string? status) => string.Equals(status, "Closed", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a change from <paramref name="from"/> to <paramref name="to"/> closes the ticket (and so passes the gate).</summary>
    public static bool IsClosing(string? from, string? to) => IsClosed(to) && !IsClosed(from);
}

/// <summary>An open blocking task of a ticket that refused closure.</summary>
public sealed record OpenBlockingTask(Guid LinkId, string Provider, string Key, string? Title, string? Status, string StatusCategory, string? Url);

/// <summary>A ticket cannot be closed: blocking linked tasks are not done (answered as 409 Conflict).</summary>
public sealed class TicketClosureBlockedException : Exception
{
    public Guid TicketId { get; }
    public IReadOnlyList<OpenBlockingTask> OpenTasks { get; }

    public TicketClosureBlockedException(Guid ticketId, IReadOnlyList<TicketTaskLink> openLinks)
        : base(Describe(openLinks))
    {
        TicketId = ticketId;
        OpenTasks = openLinks
            .Select(l => new OpenBlockingTask(l.Id, l.Provider, l.ExternalKey, l.Title, l.Status, l.StatusCategory, l.Url))
            .ToList();
    }

    private static string Describe(IReadOnlyList<TicketTaskLink> openLinks)
    {
        var keys = string.Join(", ", openLinks.Select(l => $"{l.ExternalKey} ({l.Status ?? l.StatusCategory})"));
        return openLinks.Count == 1
            ? $"The ticket cannot be closed while its linked task {keys} is not done."
            : $"The ticket cannot be closed while {openLinks.Count} linked tasks are not done: {keys}.";
    }
}
