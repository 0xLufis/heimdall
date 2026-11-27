namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Core;
using Heimdall.Shared.Lua.Models;

/// <summary>
/// Service coordinating sandboxed Lua script execution, plant rule lifecycle,
/// telemetry hooks, SLA evaluations, and dynamic UI extensions.
/// </summary>
/// <summary>A tenant user tried to change a script it may only read (a global script), or to create one without an organisation.</summary>
public sealed class LuaScriptAccessDeniedException(string message) : UnauthorizedAccessException(message);

public interface ILuaAutomationService
{
    Task<IReadOnlyList<LuaScriptRecord>> ListScriptsAsync(CancellationToken cancellationToken = default);
    Task<LuaScriptRecord?> GetScriptAsync(Guid id, CancellationToken cancellationToken = default);
    Task<LuaScriptRecord> CreateScriptAsync(LuaScriptRecord script, string? createdBy = null, CancellationToken cancellationToken = default);
    Task<LuaScriptRecord?> UpdateScriptAsync(Guid id, LuaScriptRecord script, CancellationToken cancellationToken = default);
    Task<bool> DeleteScriptAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>Runs a stored script. Returns null when the script does not exist.</summary>
    /// <summary>Runs a stored script; with <paramref name="dryRun"/> its writes are recorded, not applied, and the script's run status is left unchanged.</summary>
    Task<LuaExecutionResult?> RunScriptAsync(Guid id, Dictionary<string, object?>? context = null, bool dryRun = false, CancellationToken cancellationToken = default);
    /// <summary>Runs ad-hoc code (editor / KPI test run); a dry run by default: writes are recorded in the result, not applied.</summary>
    Task<LuaExecutionResult> TestExecuteAsync(string code, Dictionary<string, object?>? context = null, bool dryRun = true, CancellationToken cancellationToken = default);
    Task<IReadOnlyCollection<LuaUiExtension>> GetUiExtensionsAsync(LuaUiTargetZone? zone = null, CancellationToken cancellationToken = default);

    /// <summary>Invokes a registered UI action. Returns null when no active script registers the extension.</summary>
    Task<LuaExecutionResult?> InvokeUiActionAsync(string extensionId, Dictionary<string, object?>? context = null, CancellationToken cancellationToken = default);
    /// <summary>TelemetryChange scripts for a point submitted through the API (the caller's scope; a tenant only for machines it sees).</summary>
    Task<IReadOnlyList<LuaExecutionResult>> EvaluateTelemetryChangeAsync(string machineId, string metric, double value, CancellationToken cancellationToken = default);

    /// <summary>
    /// TelemetryChange scripts for an ingested point of a machine owned by <paramref name="machineOrganizationId"/>:
    /// that organisation's scripts (in its scope) and the global ones (platform scope, writes only to rows
    /// without an organisation). Other organisations' scripts never see it.
    /// </summary>
    Task<IReadOnlyList<LuaExecutionResult>> EvaluateTelemetryChangeForMachineAsync(string machineId, string? machineOrganizationId, string metric, double value, CancellationToken cancellationToken = default);

    /// <summary>
    /// The ingestion entry point for a station sample of a machine owned by <paramref name="machineOrganizationId"/>:
    /// feeds every metric into the Lua telemetry ring buffer at once and queues the TelemetryChange runs (one per metric,
    /// the same scripts and scopes as <see cref="EvaluateTelemetryChangeForMachineAsync"/>) for background workers. It
    /// never waits for a script; when the queue is full the sample's runs are dropped and counted.
    /// </summary>
    Task QueueTelemetryChangeForMachineAsync(string machineId, string? machineOrganizationId, IReadOnlyList<(string Metric, double Value)> metrics, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LuaExecutionResult>> EvaluateSlaPreventiveRulesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Outcome of <see cref="ILuaScriptOwnerRunner.RunInOwnerScopeAsync"/>.</summary>
/// <param name="Script">The script as it was run (its last-execution fields updated).</param>
/// <param name="WritesApplied">Writes the run applied successfully.</param>
/// <param name="TimedOut">The run exceeded its time budget.</param>
/// <param name="RunAs">Name of the user the run executed (or was refused) as; null for a script without a run-as user.</param>
public sealed record LuaOwnerRunResult(LuaScriptRecord Script, LuaExecutionResult Result, int WritesApplied, bool TimedOut, string? RunAs = null);

/// <summary>
/// Unattended runs of a stored script (the scheduler and "run now"): the script runs in its owner's scope like
/// trigger runs (an organisation's script reads that organisation's rows and writes only its own; a global
/// script runs in the platform scope and writes only rows without an organisation), through the same sandbox,
/// with a per-run time budget.
/// </summary>
public interface ILuaScriptOwnerRunner
{
    /// <summary>Runs script <paramref name="scriptId"/> for real; null when it does not exist.</summary>
    /// <param name="run">
    /// Who the run executes as when not the script's own run-as user (a schedule's last editor), and the stations
    /// and machine groups it is confined to (a schedule's declared targets).
    /// </param>
    Task<LuaOwnerRunResult?> RunInOwnerScopeAsync(Guid scriptId, Dictionary<string, object?>? context, TimeSpan maxExecutionTime,
        CancellationToken cancellationToken = default, Heimdall.Backend.Api.Services.LuaAccess.LuaRunOptions? run = null);

    /// <summary>
    /// Runs every active <see cref="LuaScriptTriggerType.SlaPreventiveCheck"/> script, each in its owner's scope as its
    /// run-as user (the periodic check of <c>LuaScheduleRunner</c>; <c>POST /api/v1/lua/sla/evaluate</c> runs the same).
    /// </summary>
    Task<IReadOnlyList<LuaExecutionResult>> EvaluateSlaPreventiveRulesAsync(CancellationToken cancellationToken = default);
}
