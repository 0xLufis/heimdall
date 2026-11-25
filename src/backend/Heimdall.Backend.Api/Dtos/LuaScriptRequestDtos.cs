namespace Heimdall.Backend.Api.Dtos;

// Request / response types of LuaScriptController (moved out of the controller file; JSON shapes unchanged).

/// <param name="Code">Lua source.</param>
/// <param name="Context">Globals passed to the script (<c>context_machine_id</c>, <c>context_test_mode</c> ...).</param>
/// <param name="DryRun">Default true: writes are recorded in <c>recordedWrites</c>, not applied. False executes them for real.</param>
public record ExecuteLuaRequestDto(
    string Code,
    Dictionary<string, object?>? Context = null,
    bool DryRun = true
);

public record InvokeUiActionRequestDto(
    Dictionary<string, object?>? Context = null
);

public record EvaluateTelemetryLuaRequestDto(
    string MachineId,
    string Metric,
    double Value
);
