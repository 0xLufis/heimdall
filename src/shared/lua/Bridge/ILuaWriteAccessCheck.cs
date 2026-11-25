namespace Heimdall.Shared.Lua.Bridge;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// A write a dry run asks about (<see cref="ILuaWriteAccessCheck"/>): the Lua operation as a dry run records it
/// (<c>machines.update_status</c>, <c>tickets.create</c>, ...) and the arguments the access rules look at.
/// </summary>
/// <param name="Operation">The recorded operation name.</param>
/// <param name="Target">The machine (machine writes, <c>telemetry.emit</c>), ticket id (ticket status / escalation) or group
/// (groupings) the write addresses.</param>
/// <param name="MachineId">The station of a ticket to create.</param>
/// <param name="Member">The member of a groupings write.</param>
/// <param name="GroupType">The group type of a groupings write (<c>machine</c>, <c>user</c>).</param>
public sealed record LuaWriteCheck(string Operation, string? Target = null, Guid? MachineId = null, string? Member = null, string? GroupType = null);

/// <summary>
/// Optional capability of a plant data provider that enforces access (the backend's <c>DbPlantDataProvider</c>): tells a
/// dry run (<see cref="DryRunLuaPlantDataProvider"/>) whether the real run would refuse a write because of the run's
/// rights, schedule targets or tenant scope, without performing it. Providers without access rules do not implement it.
/// </summary>
public interface ILuaWriteAccessCheck
{
    /// <summary>
    /// Why the real run would refuse <paramref name="write"/>, or null when it would be allowed as far as access goes (a
    /// missing target is the dry run's own existence check, not a refusal). Records the refusal in the run's access notes,
    /// as the real write does.
    /// </summary>
    Task<string?> WriteRefusalAsync(LuaWriteCheck write, CancellationToken cancellationToken = default);
}
