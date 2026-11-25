namespace Heimdall.Agent.Daemon.Infrastructure.Opc;

using System;
using System.Collections;
using System.Collections.Generic;
using global::Opc.Ua;

/// <summary>
/// Converts OPC UA variant values into the plain .NET values the telemetry converter understands.
/// Structures (ExtensionObjects), arrays nested deeper than two levels and other types without a plain
/// form have no value: <see cref="TryToPlain"/> returns false and <see cref="ToPlain"/> null, so the
/// caller reports the point as bad ("structure not supported") instead of publishing a type name.
/// </summary>
public static class OpcUaValueConverter
{
    /// <summary>The longest array (or array of arrays) kept; further elements are dropped.</summary>
    public const int MaxArrayElements = 256;

    /// <summary>The plain value, or null when there is none (no value, or a type without a plain form).</summary>
    public static object? ToPlain(object? value) => TryToPlain(value, out var plain) ? plain : null;

    /// <summary>
    /// Converts <paramref name="value"/>; false when it has no plain form (a structure, an array nested
    /// deeper than two levels, an array holding such a value, a matrix, XML, ...).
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
            case DateTime dt:
                plain = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
                return true;
            case LocalizedText text:
                plain = text.Text;
                return true;
            case QualifiedName name:
                plain = name.Name;
                return true;
            case NodeId nodeId:
                plain = nodeId.ToString();
                return true;
            case ExpandedNodeId expandedNodeId:
                plain = expandedNodeId.ToString();
                return true;
            case StatusCode status:
                plain = status.ToString();
                return true;
            case Uuid uuid:
                plain = uuid.ToString();
                return true;
            case Guid guid:
                plain = guid.ToString();
                return true;
            case byte[] bytes:
                plain = bytes;
                return true;
            case Variant variant:
                return TryToPlain(variant.Value, depth, out plain);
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
                // ExtensionObject (a structure, decoded or not), deeper arrays, Matrix, XmlElement, DiagnosticInfo, ...
                return false;
        }
    }
}
