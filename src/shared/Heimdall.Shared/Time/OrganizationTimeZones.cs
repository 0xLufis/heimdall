namespace Heimdall.Shared.Time;

/// <summary>
/// Time zones of organisations (<c>organization_settings.time_zone</c>): IANA ids, <c>UTC</c> when an
/// organisation has none. Used wherever a zone is needed and none is given: Lua schedules, the day
/// buckets of the ticket trend and of the escalation overview.
/// </summary>
public static class OrganizationTimeZones
{
    /// <summary>The zone of an organisation that has not chosen one, and of rows without an organisation.</summary>
    public const string DefaultId = "UTC";

    /// <summary>Longest stored id (IANA names are at most 32 characters today; room for more).</summary>
    public const int MaxIdLength = 64;

    /// <summary>
    /// Resolves an IANA time zone id (<c>Europe/Berlin</c>, <c>America/New_York</c>, <c>UTC</c>). Windows ids
    /// (<c>W. Europe Standard Time</c>) are refused: the id is stored and shown as given, and must mean the
    /// same on a Linux and a Windows host.
    /// </summary>
    public static bool TryResolve(string? id, out TimeZoneInfo zone)
    {
        zone = TimeZoneInfo.Utc;
        if (string.IsNullOrWhiteSpace(id)) return false;
        var trimmed = id.Trim();
        if (trimmed.Length > MaxIdLength) return false;
        if (string.Equals(trimmed, DefaultId, StringComparison.OrdinalIgnoreCase)) return true;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(trimmed, out var found)) return false;
        if (!found.HasIanaId) return false;
        zone = found;
        return true;
    }

    /// <summary>The canonical spelling to store: <c>UTC</c>, otherwise the id as the system knows it.</summary>
    public static string? Normalize(string? id) =>
        !TryResolve(id, out var zone) ? null : ReferenceEquals(zone, TimeZoneInfo.Utc) ? DefaultId : zone.Id;

    /// <summary>The zone for a stored id; UTC for a missing or no longer known one.</summary>
    public static TimeZoneInfo ResolveOrUtc(string? id) => TryResolve(id, out var zone) ? zone : TimeZoneInfo.Utc;

    /// <summary>The calendar day <paramref name="instant"/> falls on in <paramref name="zone"/>.</summary>
    public static DateOnly LocalDay(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>
    /// The instant <paramref name="day"/> begins in <paramref name="zone"/>. A day is 23 or 25 hours long across
    /// a daylight-saving change, so day buckets must come from here, never from adding 24 hours. Where local
    /// midnight does not exist (zones that switch at 00:00) the day begins at the first instant after the gap;
    /// where it occurs twice, at the first occurrence.
    /// </summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Step over a gap at midnight minute by minute (gaps are at most a few hours, in practice 30-60 minutes).
        for (var i = 0; i < 24 * 60 && zone.IsInvalidTime(local); i++) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local)
            ? zone.GetAmbiguousTimeOffsets(local).Max() // the earlier instant has the larger offset
            : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    /// <summary>The <paramref name="days"/> local days ending with the day of <paramref name="now"/>, oldest first.</summary>
    public static IReadOnlyList<LocalDayWindow> LastDays(DateTimeOffset now, TimeZoneInfo zone, int days)
    {
        var today = LocalDay(now, zone);
        var result = new List<LocalDayWindow>(days);
        for (var d = days - 1; d >= 0; d--)
        {
            var day = today.AddDays(-d);
            result.Add(new LocalDayWindow(day, StartOfDay(day, zone), StartOfDay(day.AddDays(1), zone)));
        }
        return result;
    }
}

/// <summary>One local calendar day as a half-open UTC interval.</summary>
public readonly record struct LocalDayWindow(DateOnly Day, DateTimeOffset Start, DateTimeOffset End)
{
    public bool Contains(DateTimeOffset instant) => instant >= Start && instant < End;
    /// <summary><c>yyyy-MM-dd</c>.</summary>
    public string Key => Day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
}
