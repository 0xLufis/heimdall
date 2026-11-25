using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;

namespace Heimdall.Infrastructure.Services.LuaAccess;

/// <summary>
/// The user a Lua run executes as, as that user is now: role, policies held, organisations. Resolved when the run
/// starts (never stored), so a role change, a lost membership or a suspension applies to the next run.
/// </summary>
public sealed class LuaRunIdentity
{
    public string UserId { get; init; } = string.Empty;
    public string UserName { get; init; } = string.Empty;
    public string Role { get; init; } = HeimdallRoles.User;
    /// <summary>Authorization policies (Program.cs) the user satisfies now.</summary>
    public IReadOnlySet<string> Policies { get; init; } = new HashSet<string>();
    /// <summary>Organisations the user is a member of now.</summary>
    public IReadOnlySet<string> OrganizationIds { get; init; } = new HashSet<string>();

    /// <summary>Not tenant-scoped (<see cref="AuthorizationPolicies.PlantWideAccess"/>).</summary>
    public bool PlantWide => Policies.Contains(AuthorizationPolicies.PlantWideAccess);

    public bool Holds(string policy) => Policies.Contains(policy);
}

/// <summary>Who may do what from a script: the rules the REST API applies to the same writes.</summary>
public static class LuaAccessRules
{
    /// <summary>
    /// What the system user (<see cref="LuaSystemUser"/>) holds, and nothing else: running scripts
    /// (RemoteExecution), every organisation's rows (PlantWideAccess: premade scripts are global and a global
    /// script needs it), and MaintenanceOperations, i.e. <c>tickets.write</c> and <c>tasks.write</c>, the only writes
    /// the shipped scripts perform (threshold tickets, preventive maintenance, overdue-task escalation). Not machine,
    /// machine-group or personnel-group writes and no administration: a premade script that needs more gets it
    /// through an access request, approved for its source by a platform administrator.
    /// </summary>
    public static readonly IReadOnlySet<string> SystemPolicies = new HashSet<string>(StringComparer.Ordinal)
    {
        AuthorizationPolicies.RemoteExecution, AuthorizationPolicies.PlantWideAccess, AuthorizationPolicies.MaintenanceOperations
    };

    /// <summary>The identity of the system user: fixed, never read from the user directory.</summary>
    public static LuaRunIdentity SystemIdentity { get; } = new()
    {
        UserId = LuaSystemUser.Id,
        UserName = LuaSystemUser.DisplayName,
        Role = "system",
        Policies = SystemPolicies
    };

    /// <summary>The policy the REST API requires for the write a right stands for.</summary>
    public static string RequiredPolicy(string right) => right switch
    {
        LuaAccessRights.MachineGroupsWrite => AuthorizationPolicies.EndpointConfigManagement,
        LuaAccessRights.MachinesWrite => AuthorizationPolicies.EndpointConfigManagement,
        LuaAccessRights.TicketsWrite => AuthorizationPolicies.MaintenanceOperations,
        LuaAccessRights.TasksWrite => AuthorizationPolicies.MaintenanceOperations,
        LuaAccessRights.PersonnelGroupsWrite => AuthorizationPolicies.DelegationManagement,
        _ => throw new ArgumentOutOfRangeException(nameof(right), right, "Unknown Lua access right.")
    };

    /// <summary>
    /// Whether the user may write rows of <paramref name="organizationId"/> (null = rows without an organisation):
    /// plant-wide access everywhere; otherwise the organisations the user is a member of. Rows without an
    /// organisation are read-only for tenants, except platform-managed machine groups, which engineering
    /// administration may change (as in <c>MachineGroupController</c>).
    /// </summary>
    public static bool InScope(LuaRunIdentity identity, string right, string? organizationId)
    {
        if (identity.PlantWide) return true;
        if (!string.IsNullOrEmpty(organizationId)) return identity.OrganizationIds.Contains(organizationId);
        return right == LuaAccessRights.MachineGroupsWrite && identity.Holds(AuthorizationPolicies.EngineeringAdministration);
    }

    /// <summary>Whether the user holds <paramref name="right"/> for rows of <paramref name="organizationId"/> by their own rights.</summary>
    public static bool Holds(LuaRunIdentity identity, string right, string? organizationId) =>
        LuaAccessRights.IsKnown(right) && identity.Holds(RequiredPolicy(right)) && InScope(identity, right, organizationId);

    /// <summary>
    /// Why a script may not run as <paramref name="identity"/>, or null. Running a script needs RemoteExecution, and
    /// the script's organisation must be one the user still belongs to (a global script reads every organisation:
    /// plant-wide access).
    /// </summary>
    public static string? RunRefusal(LuaRunIdentity identity, string? scriptOrganizationId)
    {
        if (!identity.Holds(AuthorizationPolicies.RemoteExecution))
        {
            return $"run-as user '{identity.UserName}' (role {identity.Role}) no longer holds the RemoteExecution right";
        }
        if (identity.PlantWide) return null;
        if (string.IsNullOrEmpty(scriptOrganizationId))
        {
            return $"run-as user '{identity.UserName}' (role {identity.Role}) has no plant-wide access, which a global script needs";
        }
        return identity.OrganizationIds.Contains(scriptOrganizationId)
            ? null
            : $"run-as user '{identity.UserName}' is not a member of the script's organisation '{scriptOrganizationId}'";
    }
}

/// <summary>
/// The access of the Lua run executing in this DI scope, consulted by <c>DbPlantDataProvider</c> for every write
/// and (for confined scheduled runs) every station it touches. Not enforced (<see cref="Enforced"/> false) for
/// dry runs and for scripts without a run-as user, which keep the restricted behaviour they had before identities.
/// </summary>
public sealed class LuaRunAccess
{
    public bool Enforced { get; private set; }
    public LuaRunIdentity? Identity { get; private set; }
    /// <summary>Rights granted to the script (approved, unexpired, for its current source), for its own scope.</summary>
    public IReadOnlySet<string> GrantedRights { get; private set; } = new HashSet<string>();
    /// <summary>The script's organisation: the scope its grants apply to.</summary>
    public string? ScriptOrganizationId { get; private set; }

    /// <summary>Stations a confined (scheduled, targeted) run may read and write; null = not confined.</summary>
    public IReadOnlySet<Guid>? TargetMachineIds { get; private set; }
    /// <summary>Machine groups a confined run may change; null = not confined.</summary>
    public IReadOnlySet<Guid>? TargetMachineGroupIds { get; private set; }

    /// <summary>Refusals of this run, in order (the run history shows why a write did nothing).</summary>
    public List<string> Refusals { get; } = new();

    public void Enforce(LuaRunIdentity identity, string? scriptOrganizationId, IEnumerable<string> grantedRights)
    {
        Identity = identity;
        ScriptOrganizationId = string.IsNullOrEmpty(scriptOrganizationId) ? null : scriptOrganizationId;
        GrantedRights = new HashSet<string>(grantedRights, StringComparer.Ordinal);
        Enforced = true;
    }

    /// <summary>Confines the run to these stations and machine groups (a schedule's declared targets).</summary>
    public void Confine(IEnumerable<Guid> machineIds, IEnumerable<Guid> machineGroupIds)
    {
        TargetMachineIds = new HashSet<Guid>(machineIds);
        TargetMachineGroupIds = new HashSet<Guid>(machineGroupIds);
    }

    public bool Confined => TargetMachineIds != null;

    public bool MachineInTargets(Guid machineId) => TargetMachineIds == null || TargetMachineIds.Contains(machineId);

    public bool MachineGroupInTargets(Guid groupId) => TargetMachineGroupIds == null || TargetMachineGroupIds.Contains(groupId);

    /// <summary>
    /// Whether the run may perform a write that needs <paramref name="right"/> on a row of
    /// <paramref name="organizationId"/>: by the run-as user's own rights, or by a grant of the script, which covers
    /// the script's own scope only. Always true when not enforced.
    /// </summary>
    public bool Allows(string right, string? organizationId)
    {
        if (!Enforced || Identity == null) return true;
        var rowOrganization = string.IsNullOrEmpty(organizationId) ? null : organizationId;
        if (LuaAccessRules.Holds(Identity, right, rowOrganization)) return true;
        if (GrantedRights.Contains(right) && rowOrganization == ScriptOrganizationId) return true;
        Refusals.Add($"{right} refused for {(rowOrganization == null ? "rows without an organisation" : $"organisation '{rowOrganization}'")}: " +
                     $"run-as user '{Identity.UserName}' (role {Identity.Role}) lacks it and the script has no grant. File an access request.");
        return false;
    }

    /// <summary>Records that a confined run touched something outside its targets.</summary>
    public void RefuseOutsideTargets(string what) => Refusals.Add($"{what} refused: outside the schedule's targets");
}

/// <summary>A write the run may not perform, where the Lua API has no "refused" return value: the run fails with this message.</summary>
public sealed class LuaAccessDeniedException : InvalidOperationException
{
    public LuaAccessDeniedException(string message) : base(message) { }
}
