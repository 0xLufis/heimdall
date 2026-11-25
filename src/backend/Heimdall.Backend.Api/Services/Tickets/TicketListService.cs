namespace Heimdall.Backend.Api.Services.Tickets;

using System;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <inheritdoc />
public sealed class TicketListService : ITicketListService
{
    /// <summary>Rows per page without <c>limit</c>.</summary>
    public const int DefaultLimit = 50;
    /// <summary>Largest page a caller may ask for.</summary>
    public const int MaxLimit = 200;
    /// <summary>Longest search text used.</summary>
    public const int MaxSearchLength = 200;

    /// <summary>Sorts, in the BFF's vocabulary.</summary>
    public static readonly IReadOnlyList<string> Sorts = new[] { "lifecycle", "created", "priority", "sla", "title" };

    /// <summary>Tickets without an SLA due date sort after every dated one.</summary>
    private static readonly DateTimeOffset NoSlaDue = new(2200, 1, 1, 0, 0, 0, TimeSpan.Zero);

    // Reached through reflection so the keyset predicate is an expression tree EF translates (string and
    // uuid comparisons in SQL); the culture / ordinal analyzers do not apply to SQL comparisons.
    private static readonly MethodInfo StringCompare = typeof(string).GetMethod(nameof(string.Compare), new[] { typeof(string), typeof(string) })!;
    private static readonly MethodInfo GuidCompareTo = typeof(Guid).GetMethod(nameof(Guid.CompareTo), new[] { typeof(Guid) })!;

    private readonly AppDbContext _db;
    private readonly bool _isNpgsql;

    public TicketListService(AppDbContext db)
    {
        _db = db;
        _isNpgsql = db.Database.IsNpgsql();
    }

    /// <inheritdoc />
    public async Task<TicketPageDto> GetPageAsync(string? status, TicketListQuery query, CancellationToken cancellationToken = default)
    {
        var sort = string.IsNullOrWhiteSpace(query.Sort) ? "lifecycle" : query.Sort.Trim().ToLowerInvariant();
        if (!Sorts.Contains(sort)) throw new TicketListQueryException($"Unknown sort '{query.Sort}'.");
        var dir = string.IsNullOrWhiteSpace(query.Dir) ? "asc" : query.Dir.Trim().ToLowerInvariant();
        if (dir is not ("asc" or "desc")) throw new TicketListQueryException($"Unknown direction '{query.Dir}'.");
        var descending = dir == "desc";
        var limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, MaxLimit);
        var cursor = string.IsNullOrWhiteSpace(query.Cursor) ? null : Cursor.Decode(query.Cursor.Trim(), sort, descending);

        var withoutStatus = ApplySearch(ApplyFilters(_db.MaintenanceTickets.AsNoTracking(), query), query.Q);
        var filtered = withoutStatus;
        if (!string.IsNullOrWhiteSpace(status) && !string.Equals(status.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var wanted = status.Trim().ToLowerInvariant();
            filtered = filtered.Where(t => t.Status.ToLower() == wanted);
        }

        var total = await filtered.CountAsync(cancellationToken);
        var counts = await withoutStatus
            .GroupBy(t => t.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var rows = await (sort switch
        {
            "created" => PageByAsync(filtered, t => t.CreatedAt, descending, cursor, c => DateTimeOffset.Parse(c, CultureInfo.InvariantCulture), limit + 1, cancellationToken),
            "priority" => PageByAsync(filtered, PriorityRank, descending, cursor, c => int.Parse(c, CultureInfo.InvariantCulture), limit + 1, cancellationToken),
            "sla" => PageByAsync(filtered, t => t.SlaDueAt ?? NoSlaDue, descending, cursor, c => DateTimeOffset.Parse(c, CultureInfo.InvariantCulture), limit + 1, cancellationToken),
            "title" => PageByAsync(filtered, t => t.Title, descending, cursor, c => c, limit + 1, cancellationToken),
            _ => PageByAsync(filtered, LifecycleRank, descending, cursor, c => int.Parse(c, CultureInfo.InvariantCulture), limit + 1, cancellationToken)
        });

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new Cursor(sort, descending, KeyOf(last, sort), last.CreatedAt, last.Id).Encode();
        }

        // One grouped query for the page; unfiltered like the closure gate (the caller's scope hides no blocking task).
        await Heimdall.Infrastructure.Repositories.TicketClosureGate.FillBlockingTaskCountsAsync(_db, rows, cancellationToken);

        return new TicketPageDto
        {
            Items = rows,
            NextCursor = nextCursor,
            Total = total,
            CountsByStatus = counts.ToDictionary(c => c.Status, c => c.Count, StringComparer.Ordinal)
        };
    }

    /// <summary>Open, InProgress, Pending, Resolved, Closed, then anything else.</summary>
    private static readonly Expression<Func<MaintenanceTicket, int>> LifecycleRank = t =>
        t.Status == "Open" ? 1 : t.Status == "InProgress" ? 2 : t.Status == "Pending" ? 3 : t.Status == "Resolved" ? 4 : t.Status == "Closed" ? 5 : 9;

    /// <summary>Most urgent first in ascending order.</summary>
    private static readonly Expression<Func<MaintenanceTicket, int>> PriorityRank = t =>
        t.Priority == "Critical" ? 1 : t.Priority == "High" ? 2 : t.Priority == "Medium" ? 3 : t.Priority == "Low" ? 4 : 9;

    private static IQueryable<MaintenanceTicket> ApplyFilters(IQueryable<MaintenanceTicket> tickets, TicketListQuery query)
    {
        if (!string.IsNullOrWhiteSpace(query.Priority) && !string.Equals(query.Priority.Trim(), "all", StringComparison.OrdinalIgnoreCase))
        {
            var priority = query.Priority.Trim().ToLowerInvariant();
            tickets = tickets.Where(t => t.Priority.ToLower() == priority);
        }
        if (query.StationId is { } station)
        {
            tickets = tickets.Where(t => t.MachineId == station);
        }
        if (!string.IsNullOrWhiteSpace(query.Group))
        {
            var group = query.Group.Trim();
            Guid? groupGuid = Guid.TryParse(group, out var parsed) ? parsed : null;
            tickets = tickets.Where(t => t.Machine != null
                && (t.Machine.GroupId == group || (groupGuid != null && (t.Machine.LineGroupId == groupGuid || t.Machine.SubLineGroupId == groupGuid))));
        }
        return tickets;
    }

    private IQueryable<MaintenanceTicket> ApplySearch(IQueryable<MaintenanceTicket> tickets, string? q)
    {
        var text = (q ?? string.Empty).Trim();
        if (text.Length == 0) return tickets;
        text = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(text, MaxSearchLength);
        if (_isNpgsql)
        {
            var pattern = "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            return tickets.Where(t =>
                EF.Functions.ILike(t.Title, pattern, "\\")
                || (t.TicketNumber != null && EF.Functions.ILike(t.TicketNumber, pattern, "\\"))
                || (t.Description != null && EF.Functions.ILike(t.Description, pattern, "\\"))
                || (t.AssignedTo != null && EF.Functions.ILike(t.AssignedTo, pattern, "\\"))
                || (t.ResponsibleDepartment != null && EF.Functions.ILike(t.ResponsibleDepartment, pattern, "\\")));
        }
        var lower = text.ToLowerInvariant();
        return tickets.Where(t =>
            t.Title.ToLower().Contains(lower)
            || (t.TicketNumber != null && t.TicketNumber.ToLower().Contains(lower))
            || (t.Description != null && t.Description.ToLower().Contains(lower))
            || (t.AssignedTo != null && t.AssignedTo.ToLower().Contains(lower))
            || (t.ResponsibleDepartment != null && t.ResponsibleDepartment.ToLower().Contains(lower)));
    }

    /// <summary>Ordered by <paramref name="key"/> (page direction), then newest first, then id; after the cursor.</summary>
    private static Task<List<MaintenanceTicket>> PageByAsync<TKey>(
        IQueryable<MaintenanceTicket> tickets,
        Expression<Func<MaintenanceTicket, TKey>> key,
        bool descending,
        Cursor? cursor,
        Func<string, TKey> parseKey,
        int take,
        CancellationToken cancellationToken)
    {
        if (cursor is not null)
        {
            TKey value;
            try
            {
                value = parseKey(cursor.Key);
            }
            catch (FormatException ex)
            {
                throw new TicketListQueryException("The cursor is not valid.", ex);
            }
            tickets = tickets.Where(After(key, value, cursor.CreatedAt, cursor.Id, descending));
        }
        var ordered = (descending ? tickets.OrderByDescending(key) : tickets.OrderBy(key))
            .ThenByDescending(t => t.CreatedAt)
            .ThenByDescending(t => t.Id);
        return ordered
            .Take(take)
            .Include(t => t.Machine)
            .Include(t => t.TargetComponent)
            .Include(t => t.ClientPc)
            .Include(t => t.Equipment)
            .ToListAsync(cancellationToken);
    }

    /// <summary><c>key beyond k OR (key = k AND (created &lt; c OR (created = c AND id &lt; i)))</c>, values as SQL parameters.</summary>
    private static Expression<Func<MaintenanceTicket, bool>> After<TKey>(
        Expression<Func<MaintenanceTicket, TKey>> key, TKey value, DateTimeOffset createdAt, Guid id, bool descending)
    {
        var ticket = key.Parameters[0];
        Expression keyValue = Expression.Property(Expression.Constant(new Captured<TKey>(value)), nameof(Captured<TKey>.Value));
        Expression createdValue = Expression.Property(Expression.Constant(new Captured<DateTimeOffset>(createdAt)), nameof(Captured<DateTimeOffset>.Value));
        Expression idValue = Expression.Property(Expression.Constant(new Captured<Guid>(id)), nameof(Captured<Guid>.Value));
        var zero = Expression.Constant(0);

        Expression beyond = typeof(TKey) == typeof(string)
            ? (descending ? Expression.LessThan(Expression.Call(StringCompare, key.Body, keyValue), zero) : Expression.GreaterThan(Expression.Call(StringCompare, key.Body, keyValue), zero))
            : (descending ? Expression.LessThan(key.Body, keyValue) : Expression.GreaterThan(key.Body, keyValue));
        var created = Expression.Property(ticket, nameof(MaintenanceTicket.CreatedAt));
        var older = Expression.LessThan(created, createdValue);
        var sameCreated = Expression.Equal(created, createdValue);
        var lowerId = Expression.LessThan(Expression.Call(Expression.Property(ticket, nameof(MaintenanceTicket.Id)), GuidCompareTo, idValue), zero);
        var tie = Expression.OrElse(older, Expression.AndAlso(sameCreated, lowerId));
        return Expression.Lambda<Func<MaintenanceTicket, bool>>(
            Expression.OrElse(beyond, Expression.AndAlso(Expression.Equal(key.Body, keyValue), tie)), ticket);
    }

    private static string KeyOf(MaintenanceTicket t, string sort) => sort switch
    {
        "created" => t.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
        "priority" => PriorityRank.Compile()(t).ToString(CultureInfo.InvariantCulture),
        "sla" => (t.SlaDueAt ?? NoSlaDue).ToString("O", CultureInfo.InvariantCulture),
        "title" => t.Title,
        _ => LifecycleRank.Compile()(t).ToString(CultureInfo.InvariantCulture)
    };

    private sealed class Captured<T>(T value)
    {
        public T Value { get; } = value;
    }

    /// <summary>Keyset cursor: last row's sort key, creation time and id, bound to the sort and direction.</summary>
    private sealed record Cursor(string Sort, bool Descending, string Key, DateTimeOffset CreatedAt, Guid Id)
    {
        private sealed record Payload(string S, string D, string K, DateTimeOffset C, Guid I);

        public string Encode() =>
            Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Payload(Sort, Descending ? "desc" : "asc", Key, CreatedAt, Id)));

        public static Cursor Decode(string value, string sort, bool descending)
        {
            Payload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<Payload>(Base64Url.DecodeFromChars(value.AsSpan()));
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException)
            {
                throw new TicketListQueryException("The cursor is not valid.", ex);
            }
            if (payload is null || payload.K is null) throw new TicketListQueryException("The cursor is not valid.");
            if (!string.Equals(payload.S, sort, StringComparison.Ordinal) || !string.Equals(payload.D, descending ? "desc" : "asc", StringComparison.Ordinal))
            {
                throw new TicketListQueryException("The cursor belongs to another sort order; start again without it.");
            }
            return new Cursor(sort, descending, payload.K, payload.C, payload.I);
        }
    }
}
