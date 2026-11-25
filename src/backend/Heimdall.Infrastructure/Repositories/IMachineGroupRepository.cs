namespace Heimdall.Infrastructure.Repositories;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Entities;

public interface IMachineGroupRepository
{
    Task<List<MachineGroup>> GetAllAsync(CancellationToken cancellationToken = default);
    Task<MachineGroup?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);
    Task<MachineGroup> CreateAsync(MachineGroup group, CancellationToken cancellationToken = default);
    Task<MachineGroup?> UpdateAsync(Guid id, MachineGroup updates, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    /// <summary>
    /// Of <paramref name="machineIds"/>, the ids that are no machine visible in the context's tenant
    /// scope (unknown, or another organization's).
    /// </summary>
    Task<List<Guid>> FindUnknownMachineIdsAsync(IEnumerable<Guid> machineIds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the group's explicit members: <see cref="MachineGroup.MachineIdsJson"/> and the
    /// <c>machine_group_memberships</c> rows both become exactly <paramref name="machineIds"/>.
    /// False when the group does not exist.
    /// </summary>
    Task<bool> SetMembersAsync(Guid groupId, IReadOnlyCollection<Guid> machineIds, string? assignedBy, CancellationToken cancellationToken = default);

    /// <summary>Adds explicit members (both stores); false when the group does not exist.</summary>
    Task<bool> AddMembersAsync(Guid groupId, IEnumerable<Guid> machineIds, string? assignedBy, CancellationToken cancellationToken = default);

    /// <summary>Removes an explicit member from both stores; false when it was no explicit member.</summary>
    Task<bool> RemoveMemberAsync(Guid groupId, Guid machineId, CancellationToken cancellationToken = default);

    /// <summary>True when the user is a member of the organization (Better-Auth <c>auth.member</c>).</summary>
    Task<bool> IsOrganizationMemberAsync(string userId, string organizationId, CancellationToken cancellationToken = default);

    /// <summary>True when the organization exists (Better-Auth <c>auth.organization</c>).</summary>
    Task<bool> OrganizationExistsAsync(string organizationId, CancellationToken cancellationToken = default);
}
