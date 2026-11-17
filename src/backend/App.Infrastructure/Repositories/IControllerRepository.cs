using App.Shared.Entities;

namespace App.Infrastructure.Repositories;

/// <summary>Outcome of <see cref="IControllerRepository.UpsertReportedDeviceAsync"/>.</summary>
/// <param name="ClientPc">The stored client PC (the unsaved report when <paramref name="Rejection"/> is set).</param>
/// <param name="InventoryChanged">True when the PC is new or its identity, address, system metadata or hardware items changed.</param>
/// <param name="Rejection">Why the report was not applied (it claims another device's identity); null when it was.</param>
public sealed record ClientPcUpsertResult(ClientPc ClientPc, bool InventoryChanged, string? Rejection = null)
{
    /// <summary>The report was refused and nothing was stored.</summary>
    public bool Rejected => Rejection != null;
}

public interface IControllerRepository
{
    Task<List<ClientPc>> GetAllAsync();
    Task<ClientPc?> GetByIdAsync(Guid id);
    Task<ClientPc> CreateAsync(ClientPc pc);
    /// <summary>
    /// Creates or updates the client PC an agent report describes. The device is the PC with the reported
    /// machine identifier; only when there is none, a PC with the reported MAC address that has no machine
    /// identifier yet (registered by an operator) is adopted. A MAC address held by a PC with another
    /// machine identifier is a conflict: the report is rejected and no PC is changed, so a spoofed MAC
    /// address or host name never rewrites another device (of any organisation) or receives its commands.
    /// <see cref="ClientPcUpsertResult.InventoryChanged"/> tells whether anything cached inventory lists
    /// show beyond the volatile live values (last seen, free disk, CPU / RAM averages) changed.
    /// <paramref name="admitNewDevice"/> decides whether a client PC may be created for an unknown device
    /// (rate and count limits); when it refuses, the report is rejected.
    /// </summary>
    Task<ClientPcUpsertResult> UpsertReportedDeviceAsync(ClientPc pc, Func<Task<bool>>? admitNewDevice = null);
    /// <summary>
    /// Changes an operator's fields of a client PC. Returns null when the PC is not visible in the context's scope;
    /// throws <see cref="App.Shared.Data.TenantWriteDeniedException"/> when a tenant scope targets a shared
    /// (organisation-less) PC, which only the platform scope changes.
    /// </summary>
    Task<ClientPc?> UpdateAsync(Guid id, string? name, string? hostname, string? macAddress, string? pinnedObjectHandle, List<Guid>? controlledMachineIds);
    /// <summary>
    /// Sets (or clears, when null) the VNC endpoint linked to a controller. Returns null when the controller does not exist
    /// in the context's scope; tenant scope and a shared (organisation-less) controller: <see cref="App.Shared.Data.TenantWriteDeniedException"/>.
    /// </summary>
    Task<ClientPc?> SetVncEndpointAsync(Guid id, App.Contracts.Inventory.RemoteAccessEndpointDto? vnc);
    /// <summary>Deletes a client PC (false when not visible); same tenant rule as <see cref="UpdateAsync"/>.</summary>
    Task<bool> DeleteAsync(Guid id);
    /// <summary>
    /// True when any client PC, of any organisation (the tenant filter does not apply), holds <paramref name="machineIdentifier"/>:
    /// agent reports are matched and commands signed by it, so it is unique (index <c>ix_client_pcs_machine_identifier</c>).
    /// </summary>
    Task<bool> MachineIdentifierInUseAsync(string machineIdentifier);
    Task<int> GetCountAsync();
    Task<int> GetActiveCountAsync(TimeSpan activeThreshold);
    Task<List<ClientPc>> GetRecentClientsAsync(int count);
    Task<DiagnosticSnapshot> CreateDiagnosticSnapshotAsync(Guid clientPcId, string userId, string? userName, string? orgId);
    Task<List<DiagnosticSnapshot>> GetSnapshotsByClientPcIdAsync(Guid clientPcId, int limit = 20);
    Task<DiagnosticSnapshot?> GetSnapshotByIdAsync(Guid snapshotId);

    /// <summary>
    /// Stores an agent crash report: matches the client PC by machine identifier, then hostname,
    /// takes its organisation, and records a Critical agent event for it.
    /// </summary>
    Task<AgentCrashReport> AddCrashReportAsync(AgentCrashReport report);

    /// <summary>Newest crash reports first, optionally for one client PC or machine identifier (tenant-filtered).</summary>
    Task<List<AgentCrashReport>> GetCrashReportsAsync(Guid? clientPcId, string? machineIdentifier, int limit);
}
