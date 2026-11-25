namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;

/// <summary>
/// Small persistent state of one Lua plugin (<c>kv.*</c>): a JSON object in <c>&lt;data dir&gt;/lua-kv.json</c>, written
/// atomically on every change (the previous file kept as <c>.bak</c>), kept across restarts, upgrades and rollbacks
/// (uninstall removes it with the data directory). Bounded: <see cref="LuaLimits.MaxKvKeys"/> keys of at most
/// <see cref="LuaLimits.MaxKvKeyLength"/> characters, each value at most <see cref="LuaLimits.MaxKvValueChars"/> JSON
/// characters, <see cref="LuaLimits.MaxKvTotalChars"/> in all. A damaged file is set aside and the store starts empty.
/// </summary>
public sealed class LuaKeyValueStore
{
    public const string FileName = "lua-kv.json";

    private readonly string _path;
    private readonly object _gate = new();
    private Dictionary<string, string>? _values;   // key -> JSON text

    public LuaKeyValueStore(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, FileName);
    }

    /// <summary>Why the store could not be read when it was loaded (it then started empty), or null.</summary>
    public string? LoadProblem { get; private set; }

    public JsonNode? Get(string key, out bool found)
    {
        lock (_gate)
        {
            found = Values.TryGetValue(key, out var json);
            return found ? JsonNode.Parse(json!) : null;
        }
    }

    public IReadOnlyList<string> Keys()
    {
        lock (_gate) return Values.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    /// <summary>Stores <paramref name="value"/> (null removes the key); the reason when it is refused.</summary>
    public string? Set(string key, JsonNode? value)
    {
        if (KeyProblem(key) is { } keyProblem) return keyProblem;
        lock (_gate)
        {
            var values = Values;
            if (value == null)
            {
                if (values.Remove(key)) Save(values);
                return null;
            }
            string json = value.ToJsonString();
            if (json.Length > LuaLimits.MaxKvValueChars) return $"the value is larger than {LuaLimits.MaxKvValueChars} JSON characters";
            if (!values.ContainsKey(key) && values.Count >= LuaLimits.MaxKvKeys) return $"the store holds {LuaLimits.MaxKvKeys} keys already";
            long total = values.Where(p => p.Key != key).Sum(p => (long)p.Key.Length + p.Value.Length) + key.Length + json.Length;
            if (total > LuaLimits.MaxKvTotalChars) return $"the store would exceed {LuaLimits.MaxKvTotalChars} characters";
            values.TryGetValue(key, out var previous);
            values[key] = json;
            try
            {
                Save(values);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (previous == null) values.Remove(key);
                else values[key] = previous;
                return "the store could not be written: " + ex.Message;
            }
            return null;
        }
    }

    public static string? KeyProblem(string? key) =>
        string.IsNullOrEmpty(key) || key.Length > LuaLimits.MaxKvKeyLength || key.Any(char.IsControl)
            ? $"a key is 1 to {LuaLimits.MaxKvKeyLength} characters without control characters"
            : null;

    private Dictionary<string, string> Values => _values ??= Load();

    private Dictionary<string, string> Load()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var defect = AtomicFile.TryRead(_path, out var bytes, out var detail);
        if (defect == FileDefect.Missing) return values;
        try
        {
            if (defect != FileDefect.None) throw new JsonException(detail ?? defect.ToString());
            if (JsonNode.Parse(bytes) is not JsonObject root) throw new JsonException("not a JSON object");
            foreach (var (key, node) in root)
                if (KeyProblem(key) == null) values[key] = node?.ToJsonString() ?? "null";
        }
        catch (JsonException ex)
        {
            LoadProblem = $"{FileName} was damaged ({ex.Message}); it was set aside and the store started empty.";
            AtomicFile.Quarantine(_path);
            values.Clear();
        }
        return values;
    }

    /// <summary>Writes the stored JSON texts as they are (no re-parsing), so a write allocates about the file's size.</summary>
    private void Save(Dictionary<string, string> values)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var (key, json) in values.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                writer.WritePropertyName(key);
                writer.WriteRawValue(json, skipInputValidation: true);
            }
            writer.WriteEndObject();
        }
        AtomicFile.Write(_path, buffer.WrittenSpan, ownerOnly: true);
    }
}
