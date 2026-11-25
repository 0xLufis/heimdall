using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Rights a Lua script's writes need (the sandbox checks them against the run-as user and the script's grants).
/// Each is the right the REST API asks for the same write.
/// </summary>
public static class LuaAccessRights
{
    /// <summary>Add / remove members of machine groups (REST: EndpointConfigManagement and the group's organisation).</summary>
    public const string MachineGroupsWrite = "machine_groups.write";
    /// <summary>Machine status and custom fields (REST: EndpointConfigManagement).</summary>
    public const string MachinesWrite = "machines.write";
    /// <summary>Create, update and escalate tickets (REST: MaintenanceOperations).</summary>
    public const string TicketsWrite = "tickets.write";
    /// <summary>Create, change and link board tasks (REST: MaintenanceOperations).</summary>
    public const string TasksWrite = "tasks.write";
    /// <summary>Add / remove members of personnel groups (REST: DelegationManagement).</summary>
    public const string PersonnelGroupsWrite = "personnel_groups.write";

    public static readonly string[] All = { MachineGroupsWrite, MachinesWrite, TicketsWrite, TasksWrite, PersonnelGroupsWrite };

    public static bool IsKnown(string? right) => right != null && All.Contains(right, StringComparer.Ordinal);

    /// <summary>
    /// Fingerprint of a script's source (SHA-256, hex). A grant names the source it was approved for and stops
    /// applying when the source changes, so an approved script cannot be edited into something else.
    /// </summary>
    public static string SourceHash(string? code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code ?? string.Empty))).ToLowerInvariant();
}

public static class LuaAccessRequestStatus
{
    /// <summary>Filed, waiting for a decision.</summary>
    public const string Pending = "Pending";
    /// <summary>Approved: a grant, in force until it expires, is revoked or the script's source changes.</summary>
    public const string Approved = "Approved";
    public const string Rejected = "Rejected";
    /// <summary>An approved grant taken back.</summary>
    public const string Revoked = "Revoked";
    /// <summary>Withdrawn by its requester before a decision.</summary>
    public const string Cancelled = "Cancelled";
    /// <summary>The script's source changed after the request was filed or approved.</summary>
    public const string Invalidated = "Invalidated";

    public static readonly string[] All = { Pending, Approved, Rejected, Revoked, Cancelled, Invalidated };
}

/// <summary>
/// A request for a right a script's run-as user lacks, and (once approved) the grant: used at run time in addition
/// to the user's own rights, for writes in the script's own scope (its organisation; rows without an organisation
/// for a global script).
/// </summary>
public class LuaAccessRequest
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ScriptId { get; set; }

    /// <summary>Script name when the request was filed (kept for the audit trail and lists).</summary>
    [MaxLength(255)]
    public string ScriptName { get; set; } = string.Empty;

    /// <summary>The script's organisation = the scope of the grant (null: a global script, rows without an organisation).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>One of <see cref="LuaAccessRights.All"/>.</summary>
    [Required, MaxLength(64)]
    public string Right { get; set; } = string.Empty;

    [Required, MaxLength(2000)]
    public string Reason { get; set; } = string.Empty;

    /// <summary><see cref="LuaAccessRights.SourceHash"/> of the script when the request was filed: what is approved.</summary>
    [Required, MaxLength(64)]
    public string SourceHash { get; set; } = string.Empty;

    [Required, MaxLength(16)]
    public string Status { get; set; } = LuaAccessRequestStatus.Pending;

    [Required, MaxLength(128)]
    public string RequestedByUserId { get; set; } = string.Empty;
    [MaxLength(255)]
    public string? RequestedByName { get; set; }
    public DateTimeOffset RequestedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Who approved or rejected.</summary>
    [MaxLength(128)]
    public string? DecidedByUserId { get; set; }
    [MaxLength(255)]
    public string? DecidedByName { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    [MaxLength(2000)]
    public string? DecisionNote { get; set; }

    /// <summary>When an approved grant stops applying; null = no expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Who revoked, cancelled or what invalidated the request.</summary>
    [MaxLength(128)]
    public string? ClosedByUserId { get; set; }
    [MaxLength(255)]
    public string? ClosedByName { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    [MaxLength(2000)]
    public string? ClosedNote { get; set; }

    /// <summary>An approved grant that applies now to a script with this source.</summary>
    public bool IsInForce(string currentSourceHash, DateTimeOffset now) =>
        Status == LuaAccessRequestStatus.Approved
        && string.Equals(SourceHash, currentSourceHash, StringComparison.Ordinal)
        && (ExpiresAt == null || ExpiresAt > now);
}
