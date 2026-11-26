namespace Heimdall.Lua.Sandbox;

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using MoonSharp.Interpreter;

/// <summary>
/// Conversions between host data and Lua values. Nothing a script receives is a CLR object: data crosses as Lua
/// primitives and fresh tables, and nothing it returns reaches the host as an interpreter object.
/// </summary>
public static class LuaValues
{
    /// <summary>Deepest nesting converted in either direction; deeper values become nil.</summary>
    public const int MaxDepth = 32;

    private static readonly JsonSerializerOptions DataProjectionOptions = new()
    {
        MaxDepth = 8,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
    };

    /// <summary>
    /// Converts CLR primitives, JsonElement / JsonNode and collections into MoonSharp values. Arbitrary CLR objects are
    /// projected through JSON (snake_case property names), never exposed as userdata.
    /// </summary>
    public static DynValue ToDynValue(Script script, object? value, int depth = 0)
    {
        if (value == null) return DynValue.Nil;
        if (depth > MaxDepth) return DynValue.Nil;
        if (value is DynValue dv) return dv;

        if (value is JsonElement je) return JsonElementToDynValue(script, je, depth);
        if (value is JsonDocument jd) return JsonElementToDynValue(script, jd.RootElement, depth);
        if (value is JsonNode node) return JsonNodeToDynValue(script, node, depth);

        if (value is string s) return DynValue.NewString(s);
        if (value is bool b) return DynValue.NewBoolean(b);
        if (value is Guid g) return DynValue.NewString(g.ToString());
        if (value is DateTimeOffset dto) return DynValue.NewString(dto.ToString("o", CultureInfo.InvariantCulture));
        if (value is DateTime dt) return DynValue.NewString(dt.ToString("o", CultureInfo.InvariantCulture));

        if (value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal)
        {
            return DynValue.NewNumber(Convert.ToDouble(value, CultureInfo.InvariantCulture));
        }

        if (value is IDictionary dict)
        {
            var table = new Table(script);
            foreach (DictionaryEntry entry in dict)
            {
                var keyStr = entry.Key?.ToString() ?? string.Empty;
                table[keyStr] = ToDynValue(script, entry.Value, depth + 1);
            }
            return DynValue.NewTable(table);
        }

        if (value is IEnumerable enumerable)
        {
            var table = new Table(script);
            int idx = 1;
            foreach (var item in enumerable)
            {
                table[idx++] = ToDynValue(script, item, depth + 1);
            }
            return DynValue.NewTable(table);
        }

        // Plain data objects: project through JSON so no CLR object (and none of its methods) leaks into Lua.
        try
        {
            var element = JsonSerializer.SerializeToElement(value, value.GetType(), DataProjectionOptions);
            return JsonElementToDynValue(script, element, depth);
        }
        catch (Exception)
        {
            return DynValue.NewString(value.ToString() ?? string.Empty);
        }
    }

    /// <summary>Converts a System.Text.Json JsonElement into a Lua primitive or nested Table.</summary>
    public static DynValue JsonElementToDynValue(Script script, JsonElement element, int depth = 0)
    {
        if (depth > MaxDepth) return DynValue.Nil;
        switch (element.ValueKind)
        {
            case JsonValueKind.True:
                return DynValue.True;
            case JsonValueKind.False:
                return DynValue.False;
            case JsonValueKind.Number:
                return element.TryGetDouble(out double d) ? DynValue.NewNumber(d) : DynValue.NewNumber(0.0);
            case JsonValueKind.String:
                return DynValue.NewString(element.GetString() ?? string.Empty);
            case JsonValueKind.Array:
                var arrTable = new Table(script);
                int idx = 1;
                foreach (var item in element.EnumerateArray())
                {
                    arrTable[idx++] = JsonElementToDynValue(script, item, depth + 1);
                }
                return DynValue.NewTable(arrTable);
            case JsonValueKind.Object:
                var objTable = new Table(script);
                foreach (var prop in element.EnumerateObject())
                {
                    objTable[prop.Name] = JsonElementToDynValue(script, prop.Value, depth + 1);
                }
                return DynValue.NewTable(objTable);
            default:
                return DynValue.Nil;
        }
    }

    /// <summary>Converts a JsonNode (null = nil) into a Lua primitive or nested Table.</summary>
    public static DynValue JsonNodeToDynValue(Script script, JsonNode? node, int depth = 0)
    {
        if (node == null || depth > MaxDepth) return DynValue.Nil;
        switch (node)
        {
            case JsonObject obj:
                var objTable = new Table(script);
                foreach (var (key, child) in obj) objTable[key] = JsonNodeToDynValue(script, child, depth + 1);
                return DynValue.NewTable(objTable);
            case JsonArray array:
                var arrTable = new Table(script);
                int idx = 1;
                foreach (var child in array) arrTable[idx++] = JsonNodeToDynValue(script, child, depth + 1);
                return DynValue.NewTable(arrTable);
            default:
                // A value created in code (JsonValue.Create(5)) has no JsonElement behind it: go through its JSON text.
                using (var document = JsonDocument.Parse(node.ToJsonString()))
                {
                    return JsonElementToDynValue(script, document.RootElement, depth);
                }
        }
    }

    /// <summary>
    /// Converts a Lua value into plain CLR data (null, bool, double, string, List, Dictionary).
    /// Bounded by <paramref name="maxNodes"/> and depth; cyclic tables are cut. Functions and
    /// other non-data values become their type name so no interpreter object reaches the host.
    /// </summary>
    public static object? ConvertDynValue(DynValue dyn, int maxNodes = 10_000)
    {
        int budget = maxNodes;
        long chars = long.MaxValue;
        return ConvertDynValue(dyn, ref budget, ref chars, 0, new HashSet<Table>(ReferenceEqualityComparer.Instance));
    }

    /// <summary>
    /// <see cref="ToJsonNode(DynValue, int)"/> refusing a value whose strings, keys and scalars add up to more than
    /// <paramref name="maxChars"/> characters, counted while converting and before any JSON text is built (security
    /// review r9 N1: 5,000 references to one 1 MB string are 5,000 nodes but 5 GB of JSON). The JSON text is then at most
    /// about six times <paramref name="maxChars"/> (escaping). False when the value is too large.
    /// </summary>
    public static bool TryToJsonNode(DynValue dyn, int maxNodes, long maxChars, out JsonNode? node)
    {
        int budget = maxNodes;
        long chars = maxChars;
        var converted = ConvertDynValue(dyn, ref budget, ref chars, 0, new HashSet<Table>(ReferenceEqualityComparer.Instance));
        node = chars < 0 ? null : ToJsonNode(converted);
        return chars >= 0;
    }

    /// <summary>Characters charged for a scalar: its text, roughly as JSON writes it.</summary>
    private static long Cost(DynValue dyn) => dyn.Type switch
    {
        DataType.String => dyn.String.Length + 2L,
        DataType.Number => 24,
        DataType.Boolean => 5,
        DataType.Nil or DataType.Void => 4,
        _ => 16 // "<function>" and the like
    };

    private static object? ConvertDynValue(DynValue dyn, ref int budget, ref long chars, int depth, HashSet<Table> visiting)
    {
        if (--budget < 0 || chars < 0) return null;
        if (dyn.Type != DataType.Table && dyn.Type != DataType.Tuple && (chars -= Cost(dyn)) < 0) return null;

        switch (dyn.Type)
        {
            case DataType.Nil:
            case DataType.Void:
                return null;
            case DataType.Boolean:
                return dyn.Boolean;
            case DataType.Number:
                return dyn.Number;
            case DataType.String:
                return dyn.String;
            case DataType.Tuple:
                return dyn.Tuple.Length > 0 ? ConvertDynValue(dyn.Tuple[0], ref budget, ref chars, depth, visiting) : null;
            case DataType.Table:
                var table = dyn.Table;
                if (depth >= MaxDepth || !visiting.Add(table)) return null;
                try
                {
                    int length = table.Length;
                    bool isArray = length > 0 && table.Keys.All(k => k.Type == DataType.Number);
                    if (isArray)
                    {
                        var list = new List<object?>();
                        for (int i = 1; i <= length && budget > 0 && chars >= 0; i++)
                        {
                            list.Add(ConvertDynValue(table.Get(i), ref budget, ref chars, depth + 1, visiting));
                        }
                        return list;
                    }

                    var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                    foreach (var pair in table.Pairs)
                    {
                        if (budget <= 0 || chars < 0) break;
                        string key = pair.Key.ToPrintString();
                        if ((chars -= key.Length + 3L) < 0) break;
                        dict[key] = ConvertDynValue(pair.Value, ref budget, ref chars, depth + 1, visiting);
                    }
                    return dict;
                }
                finally
                {
                    visiting.Remove(table);
                }
            default:
                return $"<{dyn.Type.ToString().ToLowerInvariant()}>";
        }
    }

    /// <summary>
    /// The Lua value as JSON (via <see cref="ConvertDynValue(DynValue, int)"/>): nil is <c>null</c>, functions become
    /// <c>"&lt;function&gt;"</c>, non-finite numbers <c>null</c>. Bounded by <paramref name="maxNodes"/>.
    /// </summary>
    public static JsonNode? ToJsonNode(DynValue dyn, int maxNodes = 10_000) => ToJsonNode(ConvertDynValue(dyn, maxNodes));

    private static JsonNode? ToJsonNode(object? value) => value switch
    {
        null => null,
        bool b => JsonValue.Create(b),
        double d => double.IsFinite(d) ? JsonValue.Create(d) : null,
        string s => JsonValue.Create(s),
        List<object?> list => new JsonArray(list.Select(ToJsonNode).ToArray()),
        Dictionary<string, object?> dict => new JsonObject(dict.Select(p => new KeyValuePair<string, JsonNode?>(p.Key, ToJsonNode(p.Value)))),
        _ => JsonValue.Create(value.ToString())
    };
}
