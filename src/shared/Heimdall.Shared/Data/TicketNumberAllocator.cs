using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Heimdall.Shared.Data;

/// <summary>
/// Assigns <see cref="MaintenanceTicket.TicketNumber"/> to new tickets when they are saved, from a per-organization
/// counter (<see cref="TicketNumberCounter"/>). On PostgreSQL one atomic upsert per organization reserves a block of
/// numbers, so concurrent writers (other requests, other backend instances) never hand out the same number; a failed
/// save leaves a gap, numbers are unique but not gap-free. Other providers (tests) count through the tracked entity.
/// </summary>
internal static class TicketNumberAllocator
{
    private static readonly SemaphoreSlim NonRelationalGate = new(1, 1);

    public static async Task AssignAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var pending = db.ChangeTracker.Entries<MaintenanceTicket>()
            .Where(e => e.State == EntityState.Added && string.IsNullOrEmpty(e.Entity.TicketNumber))
            .Select(e => e.Entity)
            .ToList();
        await AssignTaskKeysAsync(db, cancellationToken);
        if (pending.Count == 0) return;

        foreach (var group in pending.GroupBy(t => TicketNumbers.CounterKey(t.OrganizationId)))
        {
            var tickets = group.OrderBy(t => t.CreatedAt).ToList();
            var last = db.Database.IsRelational()
                ? await ReserveRelationalAsync(db, group.Key, tickets.Count, cancellationToken)
                : await ReserveTrackedAsync(db, group.Key, tickets.Count, cancellationToken);
            var next = last - tickets.Count + 1;
            foreach (var ticket in tickets)
            {
                ticket.TicketNumber = TicketNumbers.Format(next++);
            }
        }
    }

    /// <summary>Assigns <see cref="TaskBoardTask.TaskKey"/> to new board tasks (same counter table, <see cref="TaskKeys.CounterKey"/>).</summary>
    private static async Task AssignTaskKeysAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var pending = db.ChangeTracker.Entries<TaskBoardTask>()
            .Where(e => e.State == EntityState.Added && string.IsNullOrEmpty(e.Entity.TaskKey))
            .Select(e => e.Entity)
            .ToList();
        foreach (var group in pending.GroupBy(t => TaskKeys.CounterKey(t.OrganizationId)))
        {
            var tasks = group.OrderBy(t => t.CreatedAt).ToList();
            var last = db.Database.IsRelational()
                ? await ReserveRelationalAsync(db, group.Key, tasks.Count, cancellationToken)
                : await ReserveTrackedAsync(db, group.Key, tasks.Count, cancellationToken);
            var next = last - tasks.Count + 1;
            foreach (var task in tasks)
            {
                task.TaskKey = TaskKeys.Format(next++);
            }
        }
    }

    /// <summary>Atomically advances the counter by <paramref name="count"/> and returns its new value.</summary>
    private static async Task<long> ReserveRelationalAsync(AppDbContext db, string key, int count, CancellationToken cancellationToken)
    {
        var entity = db.Model.FindEntityType(typeof(TicketNumberCounter))!;
        var table = StoreObjectIdentifier.Table(entity.GetTableName()!, entity.GetSchema());
        string Column(string property) => entity.FindProperty(property)!.GetColumnName(table)!;
        var qualified = table.Schema == null ? $"\"{table.Name}\"" : $"\"{table.Schema}\".\"{table.Name}\"";
        var keyColumn = Column(nameof(TicketNumberCounter.OrganizationKey));
        var lastColumn = Column(nameof(TicketNumberCounter.LastNumber));
        var sql = $"INSERT INTO {qualified} (\"{keyColumn}\", \"{lastColumn}\") VALUES ({{0}}, {{1}}) " +
                  $"ON CONFLICT (\"{keyColumn}\") DO UPDATE SET \"{lastColumn}\" = {qualified}.\"{lastColumn}\" + EXCLUDED.\"{lastColumn}\" " +
                  $"RETURNING \"{lastColumn}\" AS \"Value\"";
        var rows = await db.Database.SqlQueryRaw<long>(sql, key, (long)count).ToListAsync(cancellationToken);
        return rows.Single();
    }

    private static async Task<long> ReserveTrackedAsync(AppDbContext db, string key, int count, CancellationToken cancellationToken)
    {
        await NonRelationalGate.WaitAsync(cancellationToken);
        try
        {
            var counter = await db.TicketNumberCounters.FindAsync(new object[] { key }, cancellationToken);
            if (counter == null)
            {
                counter = new TicketNumberCounter { OrganizationKey = key };
                db.TicketNumberCounters.Add(counter);
            }
            counter.LastNumber += count;
            return counter.LastNumber;
        }
        finally
        {
            NonRelationalGate.Release();
        }
    }
}
