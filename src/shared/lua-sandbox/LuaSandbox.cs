namespace Heimdall.Lua.Sandbox;

using System;
using System.Collections.Generic;
using System.Text;
using MoonSharp.Interpreter;

/// <summary>
/// Builds the hardened MoonSharp <see cref="Script"/> both Lua hosts start from: the backend's script engine
/// (<c>Heimdall.Shared.Lua.Core.LuaScriptEngine</c>) and the edge agent's Lua plugin runtime. The host registers its own API
/// tables on the returned script and attaches a <see cref="LuaSandboxGuard"/>.
/// <list type="bullet">
/// <item>Only <see cref="CoreModules.Preset_HardSandbox"/> is loaded (no io / os / debug / load* / metatables /
/// coroutines / pcall), and the residual risky globals in <see cref="RemovedGlobals"/> are removed explicitly.</item>
/// <item>No CLR type is registered as userdata: scripts see plain tables and the host's callbacks.</item>
/// <item><c>string.rep</c>, <c>table.concat</c> and the growth of <c>string.gsub</c> are bounded by
/// <see cref="LuaSandboxOptions.MaxStringLength"/>, <c>unpack</c> and <c>string.byte</c> by
/// <see cref="LuaSandboxOptions.MaxUnpackValues"/>, before they allocate; <c>string.dump</c> is removed; pattern matching
/// (<c>find</c>, <c>match</c>, <c>gmatch</c>, <c>gsub</c>) is <see cref="LuaPatterns"/>, which checks the time budget
/// inside the match; the built-ins that call back into Lua from CLR frames (<c>string.gsub</c>, <c>table.sort</c>)
/// count against <see cref="LuaSandboxOptions.MaxCallbackDepth"/>.</item>
/// <item><c>print</c> goes to the host's sink (bounded by the host, e.g. <see cref="LuaOutputBuffer"/>); one line is cut at
/// <see cref="LuaSandboxOptions.MaxStringLength"/> before it is built, and <c>string.format</c> refuses a result that could
/// exceed it.</item>
/// </list>
/// </summary>
public static class LuaSandbox
{
    /// <summary>Globals removed from every sandboxed script even if the preset still defines them.</summary>
    public static readonly IReadOnlyList<string> RemovedGlobals = new[]
    {
        "os", "io", "debug", "loadfile", "dofile", "load", "loadsafe", "loadstring", "loadfilesafe",
        "package", "require", "collectgarbage", "_MOONSHARP", "getmetatable", "setmetatable",
        "rawget", "rawset", "rawequal", "rawlen", "coroutine", "pcall", "xpcall", "dynamic", "json"
    };

    /// <summary>The standard-library globals a host must not let caller-supplied values shadow.</summary>
    public static readonly IReadOnlyCollection<string> StandardGlobals = new HashSet<string>(StringComparer.Ordinal)
    {
        "print", "string", "table", "math", "bit32", "_G", "_VERSION", "assert", "error", "ipairs", "pairs", "next",
        "select", "tonumber", "tostring", "type", "unpack", "pack"
    };

    static LuaSandbox()
    {
        // No file system or process access from MoonSharp's own platform layer (io / os are not loaded anyway).
        Script.GlobalOptions.Platform = new MoonSharp.Interpreter.Platforms.LimitedPlatformAccessor();
    }

    /// <summary>
    /// Why <paramref name="code"/> must not be run (too long, precompiled bytecode), or null when it may. Empty code is
    /// accepted (the hosts treat it as a successful run that does nothing).
    /// </summary>
    public static string? Refusal(string? code, LuaSandboxOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrEmpty(code)) return null;
        if (code.Length > options.MaxScriptLength)
            return $"Script exceeds maximum allowed length of {options.MaxScriptLength} characters.";
        if (code.StartsWith('\x1b') || code.Contains('\0'))
            return "Precompiled binary Lua bytecode chunks are prohibited for security.";
        return null;
    }

    /// <summary>
    /// A fresh hardened script whose <c>print</c> writes one line per call to <paramref name="print"/>. The caller
    /// registers its API tables and attaches a <see cref="LuaSandboxGuard"/> before running anything.
    /// </summary>
    public static Script CreateScript(LuaSandboxOptions options, Action<string> print)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(print);
        var script = new Script(CoreModules.Preset_HardSandbox);
        var globals = script.Globals;

        // Preset_HardSandbox already omits io/os/debug/load*/require/metatables/coroutines/pcall;
        // remove anything that may still be present or leaks host details.
        foreach (var name in RemovedGlobals)
        {
            globals[name] = DynValue.Nil;
        }

        // string.rep is the one stdlib primitive that can allocate gigabytes in a single instruction.
        var stringLib = globals.Get("string").Table;
        stringLib["dump"] = DynValue.Nil;
        int maxStringLength = options.MaxStringLength;
        stringLib["rep"] = DynValue.NewCallback((_, args) =>
        {
            var s = args.AsType(0, "rep", DataType.String).String;
            var n = (long)args.AsType(1, "rep", DataType.Number).Number;
            var sep = args.Count > 2 && args[2].Type == DataType.String ? args[2].String : string.Empty;
            long unit = s.Length + sep.Length;
            if (n <= 0 || unit == 0) return DynValue.NewString(string.Empty);
            // Compared by division: s.Length * n overflows long for huge n (4 * 2^62 wraps to 0).
            if (n > ((long)maxStringLength + sep.Length) / unit)
            {
                throw new ScriptRuntimeException($"string.rep result exceeds the {maxStringLength} character limit.");
            }
            long total = s.Length * n + sep.Length * (n - 1);
            var sb = new StringBuilder((int)total);
            for (long i = 0; i < n; i++)
            {
                if (i > 0) sb.Append(sep);
                sb.Append(s);
            }
            return DynValue.NewString(sb.ToString());
        }, "rep");

        // Pattern matching: a governed port of Lua 5.2's matcher (budget checks inside the match, bounded gsub growth;
        // its gsub bounds the callback depth of function replacements itself).
        LuaPatterns.Install(stringLib, options);

        // Built-ins that allocate by a count the script chooses, inside one CLR call: bounded before they allocate.
        var tableLib = globals.Get("table").Table;
        int maxUnpack = options.MaxUnpackValues;
        tableLib["concat"] = DynValue.NewCallback((_, args) => Concat(args, maxStringLength), "concat");
        var unpack = DynValue.NewCallback((_, args) => Unpack(args, maxUnpack), "unpack");
        globals["unpack"] = unpack;
        if (!tableLib.Get("unpack").IsNil()) tableLib["unpack"] = unpack;
        stringLib["byte"] = DynValue.NewCallback((_, args) => Byte(args, maxUnpack), "byte");

        // Built-ins that call back into Lua from CLR frames: bound their nesting depth.
        WrapReentrant(tableLib, "sort");

        // string.format with "%s" over long arguments builds its result in one CLR call: bounded before it runs.
        var format = stringLib.Get("format");
        if (format.Type == DataType.ClrFunction)
        {
            var formatCallback = format.Callback;
            stringLib["format"] = DynValue.NewCallback((ctx, args) =>
            {
                if (FormatEstimate(args) > maxStringLength)
                    throw new ScriptRuntimeException($"string.format result exceeds the {maxStringLength} character limit.");
                return formatCallback.Invoke(ctx, args.GetArray(), args.IsMethodCall);
            }, "format");
        }

        globals["print"] = DynValue.NewCallback((_, args) =>
        {
            print(PrintLine(args, maxStringLength));
            return DynValue.Nil;
        }, "print");
        script.Options.DebugPrint = s => print(s);
        return script;
    }

    /// <summary>
    /// The line <c>print</c> writes: the arguments separated by tabs, cut at <paramref name="max"/> characters before it is
    /// built (security review r9 N1: <c>print(unpack(t))</c> over 5,000 references to a 1 MB string appended 5 GB into one
    /// StringBuilder before the host's sink could cut anything).
    /// </summary>
    public static string PrintLine(CallbackArguments args, int max)
    {
        ArgumentNullException.ThrowIfNull(args);
        var sb = new StringBuilder();
        for (int i = 0; i < args.Count; i++)
        {
            if (i > 0) sb.Append('\t');
            string text = args[i].ToPrintString();
            int room = max - sb.Length;
            if (text.Length > room)
            {
                sb.Append(text, 0, Math.Max(0, room)).Append(" [cut]");
                break;
            }
            sb.Append(text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// An upper bound of <c>string.format</c>'s result length: the format, every argument's text (a non-string counts 64)
    /// and 99 characters per conversion (Lua's widths and precisions have at most two digits).
    /// </summary>
    private static long FormatEstimate(CallbackArguments args)
    {
        if (args.Count == 0 || args[0].Type is not (DataType.String or DataType.Number)) return 0;
        string fmt = args[0].CastToString() ?? string.Empty;
        long total = fmt.Length;
        foreach (char c in fmt) if (c == '%') total += 99;
        for (int i = 1; i < args.Count; i++) total += args[i].Type == DataType.String ? args[i].String.Length : 64;
        return total;
    }

    /// <summary>
    /// <c>table.concat(list [, sep [, i [, j]]])</c> as Lua 5.2, refusing more than <paramref name="max"/> values or a
    /// result longer than <paramref name="max"/> characters before the result is built (security review r8 F2: one call
    /// over 1,000 references to a 1 MB string allocated gigabytes).
    /// </summary>
    private static DynValue Concat(CallbackArguments args, int max)
    {
        var list = args.AsType(0, "concat", DataType.Table).Table;
        string sep = args.Count > 1 && !args[1].IsNil() ? ArgString(args, 1, "concat") : string.Empty;
        double first = OptNumber(args, 2, "concat", 1);
        double last = OptNumber(args, 3, "concat", list.Length);
        if (first > last) return DynValue.NewString(string.Empty);
        if (last - first + 1 > max)
            throw new ScriptRuntimeException($"table.concat would join more than {max} values.");
        long from = (long)first;
        long to = (long)last;
        var parts = new List<string>();
        long total = 0;
        for (long k = from; k <= to; k++)
        {
            var value = list.Get(DynValue.NewNumber(k));
            if (value.Type is not (DataType.String or DataType.Number))
                throw new ScriptRuntimeException($"invalid value (at index {k}) in table for 'concat'");
            string text = value.CastToString();
            total += text.Length + (k > from ? sep.Length : 0);
            if (total > max) throw new ScriptRuntimeException($"table.concat result exceeds the {max} character limit.");
            parts.Add(text);
        }
        return DynValue.NewString(string.Join(sep, parts));
    }

    /// <summary><c>unpack(list [, i [, j]])</c> as Lua 5.2, refusing more than <paramref name="max"/> values (F2).</summary>
    private static DynValue Unpack(CallbackArguments args, int max)
    {
        var list = args.AsType(0, "unpack", DataType.Table).Table;
        double first = OptNumber(args, 1, "unpack", 1);
        double last = OptNumber(args, 2, "unpack", list.Length);
        if (first > last) return DynValue.Void;
        if (last - first + 1 > max) throw new ScriptRuntimeException($"too many results to unpack (more than {max}).");
        long from = (long)first;
        long count = (long)last - from + 1;
        var values = new DynValue[count];
        for (long k = 0; k < count; k++) values[k] = list.Get(DynValue.NewNumber(from + k));
        return DynValue.NewTuple(values);
    }

    /// <summary><c>string.byte(s [, i [, j]])</c> as Lua 5.2, refusing more than <paramref name="max"/> values (F2).</summary>
    private static DynValue Byte(CallbackArguments args, int max)
    {
        string s = ArgString(args, 0, "byte");
        double i = OptNumber(args, 1, "byte", 1);
        double j = OptNumber(args, 2, "byte", i);
        double posi = i >= 0 ? i : -i > s.Length ? 0 : s.Length + i + 1;
        double pose = j >= 0 ? j : -j > s.Length ? 0 : s.Length + j + 1;
        if (posi < 1) posi = 1;
        if (pose > s.Length) pose = s.Length;
        if (posi > pose) return DynValue.Void;
        if (pose - posi + 1 > max) throw new ScriptRuntimeException("string slice too long");
        int from = (int)posi;
        int count = (int)pose - from + 1;
        var values = new DynValue[count];
        for (int k = 0; k < count; k++) values[k] = DynValue.NewNumber(s[from - 1 + k]);
        return DynValue.NewTuple(values);
    }

    private static string ArgString(CallbackArguments args, int index, string function)
    {
        var value = index < args.Count ? args[index] : DynValue.Void;
        if (value.Type == DataType.String) return value.String;
        if (value.Type == DataType.Number) return value.CastToString();
        throw new ScriptRuntimeException($"bad argument #{index + 1} to '{function}' (string expected, got {value.Type.ToLuaTypeString()})");
    }

    private static double OptNumber(CallbackArguments args, int index, string function, double fallback)
    {
        if (index >= args.Count || args[index].IsNil()) return fallback;
        if (args[index].CastToNumber() is { } number && !double.IsNaN(number)) return Math.Truncate(number);
        throw new ScriptRuntimeException($"bad argument #{index + 1} to '{function}' (number expected, got {args[index].Type.ToLuaTypeString()})");
    }

    private static void WrapReentrant(Table lib, string name)
    {
        var original = lib.Get(name);
        if (original.Type != DataType.ClrFunction) return;
        var callback = original.Callback;
        lib[name] = DynValue.NewCallback((ctx, args) =>
        {
            var guard = LuaSandboxGuard.For(ctx.GetScript())
                ?? throw new InvalidOperationException("Sandbox guard missing.");
            using (guard.EnterCallback())
            {
                return callback.Invoke(ctx, args.GetArray(), args.IsMethodCall);
            }
        }, name);
    }
}
