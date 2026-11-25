namespace Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// Converts a value a Lua plugin wants written (a <see cref="double"/> or a <see cref="bool"/>) to the managed type of
/// an IEC 61131-3 primitive, or refuses it: nothing is ever truncated, rounded, wrapped or clamped. NaN and infinities
/// are refused for every type; an integer type takes only whole numbers within its range; REAL takes only values a
/// 32-bit float holds exactly (LREAL takes any finite number); BOOL takes only a boolean, and a number type never takes
/// a boolean. Types outside this list (strings, enumerations, date and time types) are refused.
/// </summary>
public static class AdsWriteValueConverter
{
    private static readonly Dictionary<string, (double Min, double Max, Func<double, object> Make)> Integers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SINT"] = (sbyte.MinValue, sbyte.MaxValue, v => (sbyte)v),
        ["USINT"] = (byte.MinValue, byte.MaxValue, v => (byte)v),
        ["BYTE"] = (byte.MinValue, byte.MaxValue, v => (byte)v),
        ["INT"] = (short.MinValue, short.MaxValue, v => (short)v),
        ["UINT"] = (ushort.MinValue, ushort.MaxValue, v => (ushort)v),
        ["WORD"] = (ushort.MinValue, ushort.MaxValue, v => (ushort)v),
        ["DINT"] = (int.MinValue, int.MaxValue, v => (int)v),
        ["UDINT"] = (uint.MinValue, uint.MaxValue, v => (uint)v),
        ["DWORD"] = (uint.MinValue, uint.MaxValue, v => (uint)v),
        // 64-bit: the bounds are compared as doubles; 2^63 and 2^64 themselves do not fit (exclusive below).
        ["LINT"] = (-9223372036854775808.0, 9223372036854775807.0, v => (long)v),
        ["ULINT"] = (0, 18446744073709551615.0, v => (ulong)v),
        ["LWORD"] = (0, 18446744073709551615.0, v => (ulong)v)
    };

    /// <summary>The primitive type names a write accepts.</summary>
    public static IEnumerable<string> SupportedTypes => [.. Integers.Keys, "BOOL", "REAL", "LREAL"];

    /// <summary>
    /// Converts <paramref name="value"/> for a symbol of primitive type <paramref name="typeName"/>. False, with the reason,
    /// when the value cannot be written without loss.
    /// </summary>
    public static bool TryConvert(string? typeName, object? value, out object? converted, out string? reason)
    {
        converted = null;
        reason = null;
        string type = (typeName ?? string.Empty).Trim();
        if (value == null)
        {
            reason = "no value given";
            return false;
        }

        if (string.Equals(type, "BOOL", StringComparison.OrdinalIgnoreCase))
        {
            if (value is bool flag)
            {
                converted = flag;
                return true;
            }
            reason = "a BOOL takes true or false";
            return false;
        }

        if (value is not double number)
        {
            reason = $"a {Shown(type)} takes a number";
            return false;
        }
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            reason = "NaN and infinities are not written";
            return false;
        }

        if (string.Equals(type, "LREAL", StringComparison.OrdinalIgnoreCase))
        {
            converted = number;
            return true;
        }
        if (string.Equals(type, "REAL", StringComparison.OrdinalIgnoreCase))
        {
            float single = (float)number;
            if (float.IsInfinity(single) || (double)single != number)
            {
                reason = string.Create(CultureInfo.InvariantCulture, $"{number} is not exactly a REAL (32-bit float); write an LREAL member instead");
                return false;
            }
            converted = single;
            return true;
        }

        if (Integers.TryGetValue(type, out var integer))
        {
            if (Math.Floor(number) != number)
            {
                reason = string.Create(CultureInfo.InvariantCulture, $"{number} is not a whole number ({type})");
                return false;
            }
            bool sixtyFour = type.StartsWith('L') || string.Equals(type, "ULINT", StringComparison.OrdinalIgnoreCase);
            bool inRange = number >= integer.Min && (sixtyFour ? number < integer.Max : number <= integer.Max);
            if (!inRange)
            {
                reason = string.Create(CultureInfo.InvariantCulture, $"{number} is outside the range of {type}");
                return false;
            }
            converted = integer.Make(number);
            return true;
        }

        reason = $"members of type {Shown(type)} are not written (supported: {string.Join(", ", SupportedTypes)})";
        return false;
    }

    private static string Shown(string type) => type.Length == 0 ? "an unknown type" : type;
}
