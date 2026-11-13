namespace App.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections;
using System.Collections.Generic;

/// <summary>
/// Converts values read through the ADS symbol loader into plain values: IEC primitives pass through
/// (BOOL, SINT..ULINT, REAL, LREAL, STRING), TIME / LTIME become milliseconds, DATE_AND_TIME a
/// timestamp, arrays lists (at most 256 elements). Structures are not decoded; configure each member
/// (<c>MAIN.stData.fValue</c>) as its own point.
/// </summary>
public static class AdsValueConverter
{
    public static object? ToPlain(object? value, int depth = 0)
    {
        switch (value)
        {
            case null:
                return null;
            case bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or string:
                return value;
            case TimeSpan span:
                return span.TotalMilliseconds;
            case DateTime dt:
                return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            case DateTimeOffset dto:
                return dto;
            case byte[] bytes:
                return bytes;
            case IEnumerable list when depth < 2:
                var items = new List<object?>();
                foreach (var item in list)
                {
                    items.Add(ToPlain(item, depth + 1));
                    if (items.Count >= 256) break;
                }
                return items;
            default:
                // TwinCAT wrapper types (TIME, LTIME, DT, ...) expose a readable string form.
                return value.ToString();
        }
    }
}
