using Heimdall.Shared.Entities;

namespace Heimdall.Shared.Data;

/// <summary>Lookups of client PCs by the identity their agents report.</summary>
public static class ClientPcQueries
{
    /// <summary>
    /// The client PC whose agent reports <paramref name="machineIdentifier"/>. Machine identifiers are unique
    /// (index <c>ix_client_pcs_machine_identifier</c>, refused twice by the API), so there is at most one; the
    /// order by id keeps a lookup independent of the database's scan order all the same. A null or empty
    /// identifier matches nothing (never the PCs without one).
    /// </summary>
    public static IQueryable<ClientPc> WithMachineIdentifier(this IQueryable<ClientPc> clientPcs, string? machineIdentifier) =>
        string.IsNullOrEmpty(machineIdentifier)
            ? clientPcs.Where(p => false)
            : clientPcs.Where(p => p.MachineIdentifier == machineIdentifier).OrderBy(p => p.Id);
}
