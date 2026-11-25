namespace Heimdall.Contracts.Plugins;

using System;
using System.Collections.Generic;

/// <summary>
/// How the agent runs a plugin, from <see cref="PluginManifest.RuntimeType"/>. Every runtime type other than
/// <see cref="Lua"/> is a <see cref="Process"/> plugin (the entrypoint started as a child process, OS confinement per
/// <see cref="PluginManifest.Confinement"/>), so every existing manifest keeps its meaning.
/// </summary>
public static class PluginRuntimes
{
    /// <summary>The entrypoint is started as a child process of the agent (Python, shell, executable ...).</summary>
    public const string Process = "process";

    /// <summary>
    /// The entrypoint is a Lua script the agent runs in-process in its Lua sandbox, with the native API of
    /// <c>docs/api/LUA_AGENT_API.md</c> gated by the plugin's capabilities. No OS confinement applies.
    /// </summary>
    public const string Lua = "lua";

    /// <summary>A first-party plugin compiled into the agent (<c>IBuiltInPlugin</c>).</summary>
    public const string BuiltIn = "builtin";

    /// <summary>The <see cref="PluginManifest.RuntimeType"/> value that selects <see cref="Lua"/> (compared case-insensitively).</summary>
    public const string LuaRuntimeType = "Lua";

    /// <summary>Extension a Lua plugin's entrypoint must have.</summary>
    public const string LuaEntrypointExtension = ".lua";

    /// <summary>Whether the manifest declares a Lua plugin.</summary>
    public static bool IsLua(PluginManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return string.Equals(manifest.RuntimeType?.Trim(), LuaRuntimeType, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><see cref="Lua"/> or <see cref="Process"/> for an installed plugin's manifest.</summary>
    public static string Of(PluginManifest manifest) => IsLua(manifest) ? Lua : Process;

    /// <summary>
    /// Capabilities a Lua plugin may not declare: the Lua API offers nothing that uses them (no process launch, no
    /// windows), and an in-process plugin must not look as if it had them.
    /// </summary>
    public static readonly IReadOnlyList<string> CapabilitiesWithoutLuaUse = new[] { PluginCapabilityNames.Process, PluginCapabilityNames.Display };
}

/// <summary>
/// Budgets of a Lua plugin (<see cref="PluginManifest.Lua"/>). Every value is optional: 0 = the agent's default. The
/// agent refuses values outside the ranges at registration and install (<see cref="PluginManifestRules.Validate"/>).
/// </summary>
public record PluginLuaOptions
{
    /// <summary>Default interval between two <c>on_tick</c> calls of a service plugin (1 s).</summary>
    public const int DefaultTickIntervalMs = 1_000;
    public const int MinTickIntervalMs = 100;
    public const int MaxTickIntervalMs = 86_400_000;

    /// <summary>Default time budget of one call into a service plugin (loading the script, each event handler): 1 s.</summary>
    public const int DefaultCallBudgetMs = 1_000;
    public const int MinCallBudgetMs = 10;
    public const int MaxCallBudgetMs = 30_000;

    /// <summary>Default allocation budget of one call (MiB allocated on the executing thread during the call): 32 MiB.</summary>
    public const int DefaultMemoryMb = 32;
    public const int MaxMemoryMb = 256;

    /// <summary>Milliseconds between two <c>on_tick</c> calls of a service plugin (0 = <see cref="DefaultTickIntervalMs"/>).</summary>
    public int TickIntervalMs { get; init; }

    /// <summary>
    /// Time budget of one call into a service plugin (0 = <see cref="DefaultCallBudgetMs"/>). A command plugin's run has
    /// the agent's <c>PluginExecutionTimeoutSeconds</c> instead.
    /// </summary>
    public int CallBudgetMs { get; init; }

    /// <summary>Allocation budget of one call in MiB (0 = <see cref="DefaultMemoryMb"/>).</summary>
    public int MemoryMb { get; init; }

    /// <summary>The effective tick interval.</summary>
    public static TimeSpan TickInterval(PluginLuaOptions? options) =>
        TimeSpan.FromMilliseconds(options is { TickIntervalMs: > 0 } o ? Math.Clamp(o.TickIntervalMs, MinTickIntervalMs, MaxTickIntervalMs) : DefaultTickIntervalMs);

    /// <summary>The effective time budget of one service call.</summary>
    public static TimeSpan CallBudget(PluginLuaOptions? options) =>
        TimeSpan.FromMilliseconds(options is { CallBudgetMs: > 0 } o ? Math.Clamp(o.CallBudgetMs, MinCallBudgetMs, MaxCallBudgetMs) : DefaultCallBudgetMs);

    /// <summary>The effective allocation budget of one call, in bytes.</summary>
    public static long MemoryBytes(PluginLuaOptions? options) =>
        (options is { MemoryMb: > 0 } o ? Math.Min(o.MemoryMb, MaxMemoryMb) : DefaultMemoryMb) * 1024L * 1024L;
}
