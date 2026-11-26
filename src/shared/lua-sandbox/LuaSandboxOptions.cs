namespace Heimdall.Lua.Sandbox;

using System;

/// <summary>
/// Configuration options for the sandboxed Lua runtime (backend scripts and agent Lua plugins).
/// </summary>
public record LuaSandboxOptions
{
    /// <summary>Maximum wall-clock execution time allowed for a single script run before timeout.</summary>
    public TimeSpan MaxExecutionTime { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Whether to allow print statements to be captured in the execution result.</summary>
    public bool CaptureOutput { get; init; } = true;

    /// <summary>Maximum output buffer length in characters to prevent memory exhaustion.</summary>
    public int MaxOutputLength { get; init; } = 100_000;

    /// <summary>Maximum number of captured print lines.</summary>
    public int MaxOutputLines { get; init; } = 500;

    /// <summary>Maximum allowed script length in characters.</summary>
    public int MaxScriptLength { get; init; } = 65_536;

    /// <summary>
    /// Maximum bytes the script may allocate on its executing thread (cumulative). Bounds memory
    /// bombs such as repeated string doubling or unbounded table growth.
    /// </summary>
    public long MaxAllocatedBytes { get; init; } = 128L * 1024 * 1024;

    /// <summary>Maximum nesting of CLR→Lua callbacks (sort comparators, gsub functions, API handlers).</summary>
    public int MaxCallbackDepth { get; init; } = 8;

    /// <summary>
    /// Maximum length of a string produced by <c>string.rep</c> and <c>table.concat</c> (and the number of values
    /// <c>table.concat</c> joins), and the most a <c>string.gsub</c> result may grow beyond its subject. Checked before
    /// anything is allocated: these built-ins run inside one CLR call the per-instruction memory check does not reach.
    /// </summary>
    public int MaxStringLength { get; init; } = 1_000_000;

    /// <summary>Maximum number of values <c>unpack</c> / <c>table.unpack</c> and <c>string.byte</c> return from one call.</summary>
    public int MaxUnpackValues { get; init; } = 100_000;

    /// <summary>Maximum number of values (table entries) converted when returning results to the host.</summary>
    public int MaxReturnValueNodes { get; init; } = 10_000;

    /// <summary>Extra time the host waits beyond <see cref="MaxExecutionTime"/> before abandoning a run
    /// that is stuck inside a single CLR call the instruction guard cannot interrupt.</summary>
    public TimeSpan AbandonGracePeriod { get; init; } = TimeSpan.FromSeconds(2);
}
