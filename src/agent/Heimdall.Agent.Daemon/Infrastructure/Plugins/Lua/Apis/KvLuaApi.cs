namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Text.Json.Nodes;
using Heimdall.Lua.Sandbox;
using MoonSharp.Interpreter;

/// <summary>
/// <c>kv</c>: small persistent per-plugin state (<see cref="LuaKeyValueStore"/>), in the plugin's own data directory,
/// so no capability is needed.
/// </summary>
public static class KvLuaApi
{
    public static void Register(Script script, LuaApiContext ctx, LuaKeyValueStore store)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(store);
        var kv = new Table(script);

        kv["get"] = DynValue.NewCallback((_, args) =>
        {
            string? key = LuaApiContext.String(args, 0);
            if (LuaKeyValueStore.KeyProblem(key) is { } problem) return LuaApiContext.Refuse(problem);
            var value = store.Get(key!, out bool found);
            return found ? LuaValues.JsonNodeToDynValue(script, value) : DynValue.Nil;
        }, "kv.get");

        kv["set"] = DynValue.NewCallback((_, args) =>
        {
            string? key = LuaApiContext.String(args, 0);
            if (LuaKeyValueStore.KeyProblem(key) is { } keyProblem) return LuaApiContext.Refuse(keyProblem);
            var value = args.Count > 1 ? args[1] : DynValue.Nil;
            if (value.Type is not (DataType.Nil or DataType.Void or DataType.Boolean or DataType.Number or DataType.String or DataType.Table))
                return LuaApiContext.Refuse($"a {value.Type.ToString().ToLowerInvariant()} cannot be stored (nil, boolean, number, string or table)");
            if (value.Type == DataType.Number && !double.IsFinite(value.Number)) return LuaApiContext.Refuse("the number is not finite");
            JsonNode? json = null;
            // Counted before the JSON text is built (security review r9 N1); the store checks the text's length again.
            if (!value.IsNil() && !LuaValues.TryToJsonNode(value, LuaLimits.MaxReturnValueNodes, LuaLimits.MaxKvValueChars, out json))
                return LuaApiContext.Refuse($"the value is larger than {LuaLimits.MaxKvValueChars} JSON characters");
            return store.Set(key!, json) is { } problem ? LuaApiContext.Refuse(problem) : DynValue.True;
        }, "kv.set");

        kv["delete"] = DynValue.NewCallback((_, args) =>
        {
            string? key = LuaApiContext.String(args, 0);
            if (LuaKeyValueStore.KeyProblem(key) is { } keyProblem) return LuaApiContext.Refuse(keyProblem);
            store.Get(key!, out bool found);
            if (!found) return DynValue.False;
            return store.Set(key!, null) is { } problem ? LuaApiContext.Refuse(problem) : DynValue.True;
        }, "kv.delete");

        kv["keys"] = DynValue.NewCallback((_, _) =>
        {
            var list = new Table(script);
            int i = 1;
            foreach (var key in store.Keys()) list[i++] = key;
            return DynValue.NewTable(list);
        }, "kv.keys");

        script.Globals["kv"] = kv;
    }
}
