namespace Heimdall.Shared.Lua.Core;

using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using Heimdall.Shared.Lua.Bridge;
using Heimdall.Shared.Lua.Models;

/// <summary>
/// Result of a Lua script execution inside the sandbox.
/// </summary>
public record LuaExecutionResult
{
    /// <summary>Whether script execution succeeded without unhandled errors.</summary>
    public bool Success { get; init; }

    /// <summary>The return value of the script (converted to a CLR object if applicable).</summary>
    public object? ReturnValue { get; init; }

    /// <summary>Captured standard output (print statements) from the script.</summary>
    public string Output { get; init; } = string.Empty;

    /// <summary>Detailed error message if execution failed.</summary>
    public string? Error { get; init; }

    /// <summary>Wall-clock execution duration.</summary>
    public TimeSpan Duration { get; init; }

    /// <summary>List of logs captured during execution.</summary>
    public List<string> Logs { get; init; } = new();

    /// <summary>True for a dry run: the script's writes were recorded in <see cref="RecordedWrites"/>, not applied.</summary>
    public bool DryRun { get; init; }

    /// <summary>Writes a dry run recorded instead of applying (empty for a real run).</summary>
    public IReadOnlyList<LuaRecordedWrite> RecordedWrites { get; init; } = Array.Empty<LuaRecordedWrite>();

    /// <summary>Writes beyond <see cref="DryRunLuaPlantDataProvider.MaxRecordedWrites"/> a dry run did not record (still not applied).</summary>
    public int DroppedWrites { get; init; }

    /// <summary>UI extensions declared by the script during this run (consumed by the automation service).</summary>
    [JsonIgnore]
    public IReadOnlyList<LuaUiExtension> UiExtensions { get; init; } = Array.Empty<LuaUiExtension>();

    public static LuaExecutionResult FromError(string error, List<string>? logs = null)
    {
        return new LuaExecutionResult
        {
            Success = false,
            Error = error,
            Logs = logs ?? new List<string>()
        };
    }

    public static LuaExecutionResult FromSuccess(object? value, List<string>? logs = null, string output = "")
    {
        return new LuaExecutionResult
        {
            Success = true,
            ReturnValue = value,
            Output = output,
            Logs = logs ?? new List<string>()
        };
    }
}
