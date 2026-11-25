namespace Heimdall.Shared.Lua.Apis;

using MoonSharp.Interpreter;

/// <summary>Argument helpers of the Lua API tables.</summary>
internal static class LuaArguments
{
    /// <summary>
    /// An optional numeric argument: a number (or a string Lua converts to one) as given, <paramref name="fallback"/> when the
    /// argument is left out or nil. Any other value raises a Lua error naming the function and argument, as a wrong type
    /// did when the parameter was a plain CLR number.
    /// </summary>
    /// <exception cref="ScriptRuntimeException">The argument is neither nil nor a number.</exception>
    public static double OptionalNumber(DynValue? value, double fallback, string function, string argument)
    {
        if (value == null || value.IsNil()) return fallback;
        return value.CastToNumber() ?? throw new ScriptRuntimeException($"bad argument '{argument}' to '{function}' (number expected, got {value.Type.ToLuaTypeString()})");
    }
}
