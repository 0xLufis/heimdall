namespace Heimdall.Shared.Lua.Core;

using System.Globalization;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Lua.Sandbox;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Apis;
using Heimdall.Shared.Lua.Bridge;
using Heimdall.Shared.Lua.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MoonSharp.Interpreter;

/// <summary>
/// Safe sandboxed Lua Script Engine using MoonSharp.
///
/// Isolation model (the hardened script itself comes from the shared <see cref="LuaSandbox"/>, which the edge
/// agent's Lua plugin runtime uses too):
/// - Only the <see cref="CoreModules.Preset_HardSandbox"/> modules are loaded (no io/os/debug/load*/
///   metatables/coroutines/pcall), and residual risky globals are removed explicitly.
/// - No CLR types are registered as userdata; scripts only see plain tables and the domain API callbacks.
/// - Every run gets a fresh <see cref="Script"/> and a <see cref="LuaSandboxGuard"/> that bounds wall-clock
///   time, allocations and CLR re-entrancy at instruction granularity.
/// - Output, string building and host-visible return values are size-bounded.
/// </summary>
public class LuaScriptEngine : ILuaScriptEngine
{
    /// <summary>Globals the host injects; caller-supplied context may not shadow them.</summary>
    private static readonly HashSet<string> ReservedGlobals = new(StringComparer.Ordinal)
    {
        "machines", "groupings", "telemetry", "tickets", "tasks", "escalation", "ui", "events", "print", "string", "table",
        "math", "bit32", "_G", "_VERSION", "assert", "error", "ipairs", "pairs", "next", "select",
        "tonumber", "tostring", "type", "unpack", "pack"
    };

    private readonly ILuaPlantDataProvider _dataProvider;
    private readonly LuaSandboxOptions _options;
    private readonly ILogger<LuaScriptEngine> _logger;

    public ILuaPlantDataProvider DataProvider => _dataProvider;
    public MachinesLuaApi MachinesApi { get; }
    public GroupingsLuaApi GroupingsApi { get; }
    public TelemetryLuaApi TelemetryApi { get; }
    public TicketsLuaApi TicketsApi { get; }
    public TasksLuaApi TasksApi { get; }

    public LuaScriptEngine(
        ILuaPlantDataProvider dataProvider,
        LuaSandboxOptions? options = null,
        ILogger<LuaScriptEngine>? logger = null)
    {
        _dataProvider = dataProvider ?? throw new ArgumentNullException(nameof(dataProvider));
        _options = options ?? new LuaSandboxOptions();
        _logger = logger ?? NullLogger<LuaScriptEngine>.Instance;

        MachinesApi = new MachinesLuaApi(_dataProvider);
        GroupingsApi = new GroupingsLuaApi(_dataProvider);
        TelemetryApi = new TelemetryLuaApi(_dataProvider);
        TicketsApi = new TicketsLuaApi(_dataProvider);
        TasksApi = new TasksLuaApi(_dataProvider);
    }

    /// <summary>Converts CLR data into MoonSharp values (<see cref="LuaValues.ToDynValue"/>).</summary>
    public static DynValue ToDynValue(Script script, object? value, int depth = 0) => LuaValues.ToDynValue(script, value, depth);

    /// <summary>Converts a JsonElement into a Lua value (<see cref="LuaValues.JsonElementToDynValue"/>).</summary>
    public static DynValue JsonElementToDynValue(Script script, JsonElement element, int depth = 0) => LuaValues.JsonElementToDynValue(script, element, depth);

    /// <summary>Converts a Lua value into plain CLR data (<see cref="LuaValues.ConvertDynValue(DynValue, int)"/>).</summary>
    public static object? ConvertDynValue(DynValue dyn, int maxNodes = 10_000) => LuaValues.ConvertDynValue(dyn, maxNodes);

    /// <summary>
    /// Builds a fresh sandboxed MoonSharp script with domain APIs and bounded output capture.
    /// </summary>
    private Script CreateSandboxedScript(LuaOutputBuffer output, UiLuaApi uiApi)
    {
        var script = LuaSandbox.CreateScript(_options, output.Append);

        MachinesApi.Register(script);
        GroupingsApi.Register(script);
        TelemetryApi.Register(script);
        TicketsApi.Register(script);
        TasksApi.Register(script);
        uiApi.Register(script);
        new EventsLuaApi().Register(script);
        // Escalation matrix reads (escalation.matrix).
        new EscalationLuaApi(_dataProvider).Register(script);

        return script;
    }

    public Task<LuaExecutionResult> ExecuteAsync(
        string code,
        Dictionary<string, object?>? globalVariables = null,
        CancellationToken cancellationToken = default)
        => ExecuteCoreAsync(code, globalVariables, afterRun: null, cancellationToken);

    public async Task<LuaExecutionResult> ExecuteScriptRecordAsync(
        LuaScriptRecord scriptRecord,
        Dictionary<string, object?>? context = null,
        CancellationToken cancellationToken = default)
    {
        var result = await ExecuteAsync(scriptRecord.Code, context, cancellationToken);

        scriptRecord.LastExecutedAt = DateTimeOffset.UtcNow;
        scriptRecord.LastExecutionSuccess = result.Success;
        scriptRecord.LastExecutionError = result.Error is { Length: > 4000 } e ? e[..4000] : result.Error;

        return result;
    }

    /// <summary>
    /// Runs the action <paramref name="extensionId"/> of <paramref name="ownerScript"/>: the owning script is re-executed
    /// in a fresh sandbox so its declarations (and the handler closure) are rebuilt, then the handler runs within the same
    /// budget. <paramref name="beforeHandler"/> is called between the two (the backend switches the provider from
    /// recording the top level's writes to applying the handler's, <see cref="Bridge.UiActionLuaPlantDataProvider"/>).
    /// </summary>
    public Task<LuaExecutionResult> InvokeUiActionAsync(
        LuaScriptRecord ownerScript,
        string extensionId,
        Dictionary<string, object?>? context = null,
        CancellationToken cancellationToken = default,
        Action? beforeHandler = null)
    {
        return ExecuteCoreAsync(
            ownerScript.Code,
            globalVariables: null,
            afterRun: (script, ui) =>
            {
                beforeHandler?.Invoke();
                return ui.InvokeAction(script, extensionId, context);
            },
            cancellationToken);
    }

    private async Task<LuaExecutionResult> ExecuteCoreAsync(
        string code,
        Dictionary<string, object?>? globalVariables,
        Func<Script, UiLuaApi, DynValue>? afterRun,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return new LuaExecutionResult { Success = true };
        }

        if (LuaSandbox.Refusal(code, _options) is { } refusal)
        {
            return LuaExecutionResult.FromError(refusal);
        }

        var output = new LuaOutputBuffer(_options.MaxOutputLines, _options.MaxOutputLength);
        var uiApi = new UiLuaApi();
        var guard = new LuaSandboxGuard(_options, cancellationToken);
        var sw = Stopwatch.StartNew();

        LuaExecutionResult Fail(string error) => new()
        {
            Success = false,
            Error = error,
            Output = output.ToString(),
            Logs = output.Lines,
            Duration = sw.Elapsed
        };

        Script script;
        try
        {
            script = CreateSandboxedScript(output, uiApi);
            guard.Attach(script);

            if (globalVariables != null)
            {
                foreach (var (k, v) in globalVariables)
                {
                    if (string.IsNullOrEmpty(k) || ReservedGlobals.Contains(k)) continue;
                    script.Globals[k] = ToDynValue(script, v);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to prepare Lua sandbox");
            return Fail("Failed to prepare the Lua sandbox.");
        }

        var executionTask = Task.Run(() =>
        {
            guard.Begin();
            var value = script.DoString(code);
            guard.ThrowIfViolated();
            if (afterRun != null)
            {
                value = afterRun(script, uiApi);
                guard.ThrowIfViolated();
            }
            return value;
        }, CancellationToken.None);

        using (var delayCts = new CancellationTokenSource())
        {
            var watchdog = Task.Delay(_options.MaxExecutionTime + _options.AbandonGracePeriod, delayCts.Token);
            var completed = await Task.WhenAny(executionTask, watchdog).ConfigureAwait(false);
            await delayCts.CancelAsync().ConfigureAwait(false);

            if (completed != executionTask)
            {
                // The script is stuck inside a single CLR call the instruction guard cannot preempt.
                // Mark it aborted so it stops at its next instruction and observe its eventual fault.
                guard.Abort("Script execution was abandoned after exceeding its time budget.");
                _ = executionTask.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                _logger.LogWarning("Lua script exceeded its time budget inside a host call and was abandoned");
                return Fail($"Script execution timed out after exceeding {_options.MaxExecutionTime.TotalSeconds:F1}s limit.");
            }
        }

        try
        {
            var dynResult = await executionTask.ConfigureAwait(false);
            sw.Stop();
            return new LuaExecutionResult
            {
                Success = true,
                ReturnValue = ConvertDynValue(dynResult, _options.MaxReturnValueNodes),
                Output = output.ToString(),
                Logs = output.Lines,
                Duration = sw.Elapsed,
                UiExtensions = uiApi.GetAllExtensions()
            };
        }
        catch (Exception ex) when (guard.Violation != null)
        {
            // Covers violations surfacing directly and ones swallowed/wrapped by CLR frames (e.g. table.sort).
            _logger.LogInformation("Lua script terminated by sandbox guard: {Reason} ({Type})", guard.Violation, ex.GetType().Name);
            return Fail(guard.Violation);
        }
        catch (InterpreterException ex)
        {
            return Fail($"Lua error: {ex.DecoratedMessage ?? ex.Message}");
        }
        catch (IndexOutOfRangeException)
        {
            // MoonSharp's fixed-size VM stacks overflow this way on unbounded Lua recursion.
            return Fail("Lua error: stack overflow (recursion too deep).");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error executing sandboxed Lua script");
            return Fail($"Execution error: {ex.Message}");
        }
    }
}
