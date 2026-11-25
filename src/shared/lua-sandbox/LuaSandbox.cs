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
/// <item><c>string.rep</c> is bounded by <see cref="LuaSandboxOptions.MaxStringLength"/>, <c>string.dump</c> is
/// removed, and the built-ins that call back into Lua from CLR frames (<c>string.gsub</c>, <c>table.sort</c>) count
/// against <see cref="LuaSandboxOptions.MaxCallbackDepth"/>.</item>
/// <item><c>print</c> goes to the host's sink (bounded by the host, e.g. <see cref="LuaOutputBuffer"/>).</item>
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

        // Built-ins that call back into Lua from CLR frames: bound their nesting depth.
        WrapReentrant(stringLib, "gsub");
        WrapReentrant(globals.Get("table").Table, "sort");

        globals["print"] = DynValue.NewCallback((_, args) =>
        {
            var sb = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) sb.Append('\t');
                sb.Append(args[i].ToPrintString());
            }
            print(sb.ToString());
            return DynValue.Nil;
        }, "print");
        script.Options.DebugPrint = s => print(s);
        return script;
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
