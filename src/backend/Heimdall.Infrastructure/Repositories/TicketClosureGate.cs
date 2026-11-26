namespace Heimdall.Infrastructure.Repositories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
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
    /// <summary>
    /// The gate's definition of a link that holds a ticket open: it blocks closure and its task is not done
    /// (<c>Unknown</c> blocks like an open task: fail closed).
    /// </summary>
    public static readonly Expression<Func<TicketTaskLink, bool>> IsOpenBlocking =
        l => l.BlocksClosure && l.StatusCategory != TaskStatusCategories.Done;

    /// <summary><see cref="IsOpenBlocking"/> for links already loaded.</summary>
    public static readonly Func<TicketTaskLink, bool> IsOpenBlockingLink = IsOpenBlocking.Compile();

    /// <summary>Every open blocking link, read without tenant filters (a caller's scope must never hide one).</summary>
    public static IQueryable<TicketTaskLink> OpenBlockingLinks(AppDbContext db)
        => db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking().Where(IsOpenBlocking);

    /// <summary>Blocking links of the ticket that are not done, oldest first.</summary>
    public static async Task<IReadOnlyList<TicketTaskLink>> OpenBlockingLinksAsync(AppDbContext db, Guid ticketId, CancellationToken cancellationToken = default)
        => await OpenBlockingLinks(db)
            .Where(l => l.MaintenanceTicketId == ticketId)
            .OrderBy(l => l.CreatedAt)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Sets <see cref="MaintenanceTicket.BlockingTaskCount"/> on every ticket (0 without open blocking links) in one
    /// grouped query, unfiltered like the gate. The tickets may be shared cached instances: every one is overwritten.
    /// </summary>
    public static async Task FillBlockingTaskCountsAsync(AppDbContext db, IReadOnlyCollection<MaintenanceTicket> tickets, CancellationToken cancellationToken = default)
    {
        if (tickets.Count == 0) return;
        var ids = tickets.Select(t => t.Id).Distinct().ToList();
        var counts = await OpenBlockingLinks(db)
            .Where(l => ids.Contains(l.MaintenanceTicketId))
            .GroupBy(l => l.MaintenanceTicketId)
            .Select(g => new { TicketId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(c => c.TicketId, c => c.Count, cancellationToken);
        foreach (var ticket in tickets) ticket.BlockingTaskCount = counts.GetValueOrDefault(ticket.Id);
    }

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

/// <summary>
/// The ticket is Closed and the action (reserve, QR pick-up, pending) would work on it or reassign it without
/// reopening it (answered as 409 <c>TicketAlreadyClosed</c>). Reopen it with a status change first.
/// </summary>
public sealed class TicketAlreadyClosedException(Guid ticketId)
    : InvalidOperationException("The ticket is closed; reopen it (status change) before reserving, picking it up or setting it pending.")
{
    public Guid TicketId { get; } = ticketId;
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
