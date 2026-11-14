namespace App.Backend.Api.Services.LuaScheduling;

using App.Shared.Entities;
using Cronos;

/// <summary>When a schedule runs (the parts of a <see cref="LuaScriptSchedule"/> that define occurrences).</summary>
public sealed record LuaScheduleDefinition(
    LuaScheduleKind Kind,
    string? CronExpression,
    int? IntervalSeconds,
    string TimeZoneId,
    DateTimeOffset? StartsAt,
    DateTimeOffset? EndsAt)
{
    public static LuaScheduleDefinition From(LuaScriptSchedule schedule) => new(
        schedule.Kind, schedule.CronExpression, schedule.IntervalSeconds, schedule.TimeZoneId, schedule.StartsAt, schedule.EndsAt);
}

/// <summary>A schedule definition the calculator refused (shown to the user as a 400).</summary>
public sealed class LuaScheduleValidationException(string message) : Exception(message);

/// <summary>
/// Occurrence arithmetic for Lua script schedules. Cron expressions are standard 5-field expressions (Cronos)
/// evaluated in the schedule's IANA time zone, so a daily 02:30 run follows local time across DST changes: a
/// local time skipped by the spring-forward gap runs at the first instant after the gap; a time repeated in
/// autumn runs once. Intervals are absolute (UTC) and aligned to the window start, or to the Unix epoch
/// without one (every 15 minutes = :00, :15, :30, :45 UTC), so they need no stored anchor.
/// </summary>
public static class LuaScheduleCalculator
{
    /// <summary>Longest allowed interval.</summary>
    public const int MaxIntervalSeconds = 366 * 24 * 3600;

    /// <summary>Resolves an IANA (or Windows) time zone id.</summary>
    public static bool TryResolveTimeZone(string? id, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(id)) return false;
        if (string.Equals(id.Trim(), "UTC", StringComparison.OrdinalIgnoreCase)) return true;
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id.Trim(), out var found))
        {
            zone = found;
            return true;
        }
        return false;
    }

    /// <summary>Parses a 5-field cron expression; throws <see cref="LuaScheduleValidationException"/> with a readable message.</summary>
    public static CronExpression ParseCron(string? expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            throw new LuaScheduleValidationException("A cron expression is required.");
        }
        var trimmed = expression.Trim();
        if (!trimmed.StartsWith('@'))
        {
            var fields = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            if (fields != 5)
            {
                throw new LuaScheduleValidationException(
                    $"A cron expression has 5 fields (minute hour day-of-month month day-of-week); '{trimmed}' has {fields}.");
            }
        }
        try
        {
            return CronExpression.Parse(trimmed, CronFormat.Standard);
        }
        catch (CronFormatException ex)
        {
            throw new LuaScheduleValidationException($"Invalid cron expression '{trimmed}': {ex.Message}");
        }
    }

    /// <summary>
    /// Checks a definition and resolves its time zone; throws <see cref="LuaScheduleValidationException"/>. With
    /// <paramref name="requireUpcoming"/>, a definition that never fires again after <paramref name="now"/> is refused.
    /// </summary>
    public static TimeZoneInfo Validate(LuaScheduleDefinition definition, LuaScheduleOptions options, DateTimeOffset now, bool requireUpcoming = true)
    {
        if (!TryResolveTimeZone(definition.TimeZoneId, out var zone))
        {
            throw new LuaScheduleValidationException($"Unknown time zone '{definition.TimeZoneId}'. Use an IANA name such as 'Europe/Berlin' or 'UTC'.");
        }
        if (definition.StartsAt.HasValue && definition.EndsAt.HasValue && definition.EndsAt <= definition.StartsAt)
        {
            throw new LuaScheduleValidationException("The end of the window must be after its start.");
        }
        switch (definition.Kind)
        {
            case LuaScheduleKind.Cron:
                ParseCron(definition.CronExpression);
                break;
            case LuaScheduleKind.Interval:
                var min = Math.Max(1, options.MinIntervalSeconds);
                if (definition.IntervalSeconds is not int seconds || seconds < min)
                {
                    throw new LuaScheduleValidationException($"The interval must be at least {min} seconds.");
                }
                if (seconds > MaxIntervalSeconds)
                {
                    throw new LuaScheduleValidationException("The interval must be at most 366 days.");
                }
                break;
            default:
                throw new LuaScheduleValidationException($"Unknown schedule kind '{definition.Kind}'.");
        }
        if (requireUpcoming && NextAfter(definition, zone, now) == null)
        {
            throw new LuaScheduleValidationException("The schedule never runs again (check the expression and the end of the window).");
        }
        return zone;
    }

    /// <summary>The first occurrence strictly after <paramref name="after"/> inside the window; null when there is none.</summary>
    public static DateTimeOffset? NextAfter(LuaScheduleDefinition definition, TimeZoneInfo zone, DateTimeOffset after)
    {
        DateTimeOffset? next = definition.Kind switch
        {
            LuaScheduleKind.Cron => NextCron(definition, zone, after),
            LuaScheduleKind.Interval => NextInterval(definition, after),
            _ => null
        };
        if (next == null) return null;
        if (definition.EndsAt.HasValue && next > definition.EndsAt) return null;
        return next;
    }

    /// <summary>The next <paramref name="count"/> occurrences after <paramref name="after"/>.</summary>
    public static IReadOnlyList<DateTimeOffset> Upcoming(LuaScheduleDefinition definition, TimeZoneInfo zone, DateTimeOffset after, int count)
    {
        var runs = new List<DateTimeOffset>(count);
        var cursor = after;
        while (runs.Count < count && NextAfter(definition, zone, cursor) is { } next)
        {
            runs.Add(next);
            cursor = next;
        }
        return runs;
    }

    /// <summary>Occurrences in [<paramref name="from"/>, <paramref name="to"/>), counted up to <paramref name="cap"/>.</summary>
    public static int CountBetween(LuaScheduleDefinition definition, TimeZoneInfo zone, DateTimeOffset from, DateTimeOffset to, int cap = 1000)
    {
        var count = 0;
        var cursor = from.AddTicks(-1);
        while (count < cap && NextAfter(definition, zone, cursor) is { } next && next < to)
        {
            count++;
            cursor = next;
        }
        return count;
    }

    private static DateTimeOffset? NextCron(LuaScheduleDefinition definition, TimeZoneInfo zone, DateTimeOffset after)
    {
        var cron = ParseCron(definition.CronExpression);
        // Inside the window only: the window start itself counts when it is an occurrence.
        if (definition.StartsAt is { } start && start > after)
        {
            return cron.GetNextOccurrence(start, zone, inclusive: true);
        }
        return cron.GetNextOccurrence(after, zone, inclusive: false);
    }

    private static DateTimeOffset? NextInterval(LuaScheduleDefinition definition, DateTimeOffset after)
    {
        if (definition.IntervalSeconds is not int seconds || seconds <= 0) return null;
        var anchor = definition.StartsAt ?? DateTimeOffset.UnixEpoch;
        if (after < anchor) return anchor;
        var step = TimeSpan.FromSeconds(seconds).Ticks;
        var elapsed = (after - anchor).Ticks;
        var k = elapsed / step + 1;
        return anchor.AddTicks(k * step).ToUniversalTime();
    }
}
