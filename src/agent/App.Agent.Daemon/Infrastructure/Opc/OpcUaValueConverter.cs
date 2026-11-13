namespace App.Agent.Daemon.Infrastructure.Opc;

using System;
using System.Collections;
using System.Collections.Generic;
using global::Opc.Ua;

/// <summary>Converts OPC UA variant values into the plain .NET values the telemetry converter understands.</summary>
public static class OpcUaValueConverter
{
    public static object? ToPlain(object? value, int depth = 0)
    {
        switch (value)
        {
            case null:
                return null;
            case bool or sbyte or byte or short or ushort or int or uint or long or ulong or float or double or string:
                return value;
            case DateTime dt:
                return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc));
            case LocalizedText text:
                return text.Text;
            case QualifiedName name:
                return name.Name;
            case NodeId nodeId:
                return nodeId.ToString();
            case StatusCode status:
                return status.ToString();
            case Uuid uuid:
                return uuid.ToString();
            case Guid guid:
                return guid.ToString();
            case byte[] bytes:
                return bytes;
            case Variant variant:
                return ToPlain(variant.Value, depth);
            case ExtensionObject extension:
                return extension.Body is IEncodeable encodeable ? encodeable.ToString() : extension.TypeId?.ToString();
            case IEnumerable list when depth < 2:
                var items = new List<object?>();
                foreach (var item in list)
                {
                    items.Add(ToPlain(item, depth + 1));
                    if (items.Count >= 256) break;
                }
                return items;
            default:
                return value.ToString();
        }
    }
}
