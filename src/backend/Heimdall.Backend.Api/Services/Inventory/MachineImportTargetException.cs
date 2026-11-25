namespace Heimdall.Backend.Api.Services.Inventory;

using System;

/// <summary>Why a machine named by <c>machineId</c> in a machine import cannot be its target.</summary>
public enum MachineImportTargetProblem
{
    /// <summary>No machine with that id in the organisation (404).</summary>
    NotFound,

    /// <summary>The machine already has a different external id, or another machine has the import's (409).</summary>
    ExternalIdConflict
}

/// <summary>
/// Thrown by <see cref="IMachineImportService.ImportAsync"/> (dry run included) when a machine named by
/// <c>machineId</c> cannot take the import; nothing is written.
/// </summary>
public sealed class MachineImportTargetException : Exception
{
    public MachineImportTargetException(MachineImportTargetProblem problem, string message) : base(message) => Problem = problem;

    public MachineImportTargetProblem Problem { get; }
}
