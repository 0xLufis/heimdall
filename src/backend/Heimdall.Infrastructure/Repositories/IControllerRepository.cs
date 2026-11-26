using Heimdall.Shared.Entities;

namespace Heimdall.Infrastructure.Repositories;

/// <summary>Outcome of <see cref="IControllerRepository.UpsertReportedDeviceAsync"/>.</summary>
/// <param name="ClientPc">The stored client PC (the unsaved report when <paramref name="Rejection"/> is set).</param>
/// <param name="InventoryChanged">True when the PC is new or its identity, address, system metadata or hardware items changed.</param>
/// <param name="Rejection">Why the report was not applied (it claims another device's identity); null when it was.</param>
/// <param name="PendingOrganizationClaim">
/// The organisation whose unconfirmed claim this first report met: the PC was adopted without an organisation and waits
/// for a system administrator to confirm the claim; null otherwise.
/// </param>
public sealed record ClientPcUpsertResult(ClientPc ClientPc, bool InventoryChanged, string? Rejection = null, string? PendingOrganizationClaim = null)
{
    /// <summary>The report was refused and nothing was stored.</summary>
    public bool Rejected => Rejection != null;
}

/// <summary>
/// What a system-info report carries in full, for <see cref="IControllerRepository.UpsertReportedDeviceAsync"/>.
/// </summary>
/// <param name="CompleteFamilies">
/// Inventory families (<see cref="Heimdall.Contracts.Inventory.ReportedInventoryFamilies"/>) whose stored items the report
/// does not name are removed. Empty for a report that declares nothing (an agent before the declaration existed): it
/// removes no item.
/// </param>
/// <param name="MetadataSlices">The parts of <c>system_metadata</c> the report replaces; the others keep their stored values.</param>
public sealed record ReportedInventoryScope(IReadOnlySet<string> CompleteFamilies, Heimdall.Contracts.Inventory.AgentMetadataSlices MetadataSlices)
{
    /// <summary>
    /// The parents reported components name. They are resolved after the components were matched to their stored rows,
    /// against this client PC's items only.
    /// </summary>
    public IReadOnlyList<ReportedParentHint> Parents { get; init; } = Array.Empty<ReportedParentHint>();

    /// <summary>
    /// The agent replays the report from its offline spool: its values are older than what is stored, so an existing
    /// client PC keeps its current state (only the last-seen time moves forward). A new device is created from it.
    /// </summary>
    public bool IsReplay { get; init; }

    /// <summary>
    /// A report that removes no inventory item and replaces the whole agent-written metadata when it has some: the
    /// behaviour for callers that pass no scope.
    /// </summary>
    public static readonly ReportedInventoryScope NothingComplete =
        new(new HashSet<string>(), Heimdall.Contracts.Inventory.AgentMetadataSlices.All);
}

/// <summary>The parent a reported component's payload names (<c>ParentComponentName</c> / <c>ParentComponentId</c> of an extension component).</summary>
public sealed record ReportedParentHint(string ComponentName, string? ParentName, Guid? ParentId);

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
    /// Reported hardware items replace the stored ones of the same name; a stored item the report does not name
    /// is removed only when <paramref name="scope"/> declares its family complete (default: none is), and
    /// <c>system_metadata</c> is written only for the slices the scope names.
    /// </summary>
    Task<ClientPcUpsertResult> UpsertReportedDeviceAsync(ClientPc pc, Func<Task<bool>>? admitNewDevice = null, ReportedInventoryScope? scope = null);
    /// <summary>
    /// Changes an operator's fields of a client PC. Returns null when the PC is not visible in the context's scope;
    /// throws <see cref="Heimdall.Shared.Data.TenantWriteDeniedException"/> when a tenant scope targets a shared
    /// (organisation-less) PC, which only the platform scope changes.
    /// </summary>
    Task<ClientPc?> UpdateAsync(Guid id, string? name, string? hostname, string? macAddress, string? pinnedObjectHandle, List<Guid>? controlledMachineIds);
    /// <summary>
    /// Sets (or clears, when null) the VNC endpoint linked to a controller. Returns null when the controller does not exist
    /// in the context's scope; tenant scope and a shared (organisation-less) controller: <see cref="Heimdall.Shared.Data.TenantWriteDeniedException"/>.
    /// </summary>
    Task<ClientPc?> SetVncEndpointAsync(Guid id, Heimdall.Contracts.Inventory.RemoteAccessEndpointDto? vnc);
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
    /// Stores an agent crash report for the client PC whose machine identifier it names (host names are never
    /// matched), with that PC's organisation and a Critical agent event for it. Returns null and stores nothing
    /// when no client PC has the identifier: a report is never stored without its client PC.
    /// </summary>
    Task<AgentCrashReport?> AddCrashReportAsync(AgentCrashReport report);

    /// <summary>
    /// Newest crash reports first, optionally for one client PC or machine identifier (tenant-filtered). Tenant
    /// callers never see reports that belong to neither a client PC nor an organisation (stored by older versions).
    /// </summary>
    Task<List<AgentCrashReport>> GetCrashReportsAsync(Guid? clientPcId, string? machineIdentifier, int limit);
}
