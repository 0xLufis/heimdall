namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections;
using System.Collections.Generic;

/// <summary>
/// Converts values read through the ADS symbol loader into plain values: IEC primitives pass through
/// (BOOL, SINT..ULINT, REAL, LREAL, STRING), TIME / LTIME become milliseconds, DATE_AND_TIME a
/// timestamp, arrays lists (at most 256 elements, nested at most two levels). Structures are not
/// decoded: the connection hands a structured symbol's value over as <see cref="AdsStructureValue"/>
/// (the symbol loader would return its raw memory), and <see cref="TryToPlain"/> fails for it, for arrays
/// nested deeper or holding such a value, and for any other type it does not know, so the driver reports
/// the point as bad ("structure not supported") instead of publishing raw memory or a type name.
/// Configure each member (<c>MAIN.stData.fValue</c>) as its own point.
/// </summary>
public static class AdsValueConverter
{
    /// <summary>The longest array (or array of arrays) kept; further elements are dropped.</summary>
    public const int MaxArrayElements = 256;

    /// <summary>The plain value, or null when there is none (no value, or a value without a plain form).</summary>
    public static object? ToPlain(object? value) => TryToPlain(value, out var plain) ? plain : null;

    /// <summary>
    /// Converts <paramref name="value"/>; false when it has no plain form (a structure, an array nested deeper
    /// than two levels, an array holding such a value, a type this converter does not know).
    /// </summary>
    public static bool TryToPlain(object? value, out object? plain) => TryToPlain(value, 0, out plain);

    private static bool TryToPlain(object? value, int depth, out object? plain)
    {
        plain = null;
        switch (value)
        {
            case null:
                return true;
            case bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or string:
                plain = value;
                return true;
            case TimeSpan span:
                plain = span.TotalMilliseconds;
                return true;
            case DateTime dt:
                plain = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
                return true;
            case DateTimeOffset dto:
                plain = dto;
                return true;
            case byte[] bytes:
                // ARRAY OF BYTE / USINT. A structure's raw memory never gets here: the connection reports it as AdsStructureValue.
                plain = bytes;
                return true;
            case IEnumerable list when depth < 2:
                var items = new List<object?>();
                foreach (var item in list)
                {
                    if (!TryToPlain(item, depth + 1, out var element)) return false;
                    items.Add(element);
                    if (items.Count >= MaxArrayElements) break;
                }
                plain = items;
                return true;
            default:
                // AdsStructureValue, a deeper array, or a type the symbol loader's default settings do not produce
                // (dynamic values, PLCopen wrappers): no value rather than its ToString() text.
                return false;
        }
    }
}

/// <summary>
/// The value of a symbol whose type is structured (STRUCT, UNION, function block, program, or an array of
/// them), named by its PLC type: its members are not decoded, so it has no plain value.
/// </summary>
public sealed record AdsStructureValue(string TypeName);
