using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Represents a user role with specific access privileges.
/// </summary>
public partial class UserRole
{
    /// <summary>Unique identifier for the role.</summary>
    public Guid Id { get; set; }
    /// <summary>The name of the role (e.g., "admin", "operator").</summary>
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;
    /// <summary>JSON document containing the fine-grained permissions for this role.</summary>
    public JsonDocument? Privileges { get; set; }
}

/// <summary>
/// Represents a user within the system, managed by the Better-Auth framework.
/// </summary>
[Table("user", Schema = "auth")]
public class AuthUser
{
    /// <summary>Unique identifier for the user (Better-Auth ID).</summary>
    [Key]
    public string Id { get; set; } = string.Empty;
    /// <summary>Full name of the user.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Email address for authentication and notifications.</summary>
    public string Email { get; set; } = string.Empty;
    /// <summary>The assigned system-wide role.</summary>
    public string? Role { get; set; }
    /// <summary>
    /// Explicit per-user permission grants, comma-separated (e.g. "organizations.manage"). Written by
    /// the BFF (Drizzle migration 0007 adds the column); the backend turns them into permission claims.
    /// </summary>
    public string? Permissions { get; set; }
    /// <summary>Suspended by a user administrator (Better-Auth admin plugin, <c>auth.user.banned</c>).</summary>
    public bool? Banned { get; set; }
    /// <summary>List of organizations this user is a member of.</summary>
    public List<AuthMember> Members { get; set; } = new();
}

/// <summary>
/// Represents an active authentication session.
/// </summary>
[Table("session", Schema = "auth")]
public class AuthSession
{
    /// <summary>Unique identifier for the session.</summary>
    [Key]
    public string Id { get; set; } = string.Empty;
    /// <summary>The session token used for authentication.</summary>
    public string Token { get; set; } = string.Empty;
    /// <summary>Timestamp when the session will expire.</summary>
    public DateTimeOffset ExpiresAt { get; set; }
    /// <summary>The ID of the user associated with this session.</summary>
    public string UserId { get; set; } = string.Empty;
    /// <summary>Navigation property for the user.</summary>
    public AuthUser User { get; set; } = null!;
    /// <summary>The organization currently selected in this session.</summary>
    public string? ActiveOrganizationId { get; set; }
}

/// <summary>
/// Represents a tenant/organization unit within the system.
/// </summary>
[Table("organization", Schema = "auth")]
public class AuthOrganization
{
    /// <summary>Unique identifier for the organization.</summary>
    [Key]
    public string Id { get; set; } = string.Empty;
    /// <summary>The name of the organization.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>List of members belonging to this organization.</summary>
    public List<AuthMember> Members { get; set; } = new();
}

/// <summary>
/// Represents the membership relationship between a user and an organization.
/// </summary>
[Table("member", Schema = "auth")]
public class AuthMember
{
    /// <summary>Unique identifier for the membership record.</summary>
    [Key]
    public string Id { get; set; } = string.Empty;
    /// <summary>The ID of the organization.</summary>
    public string OrganizationId { get; set; } = string.Empty;
    /// <summary>Navigation property for the organization.</summary>
    public AuthOrganization Organization { get; set; } = null!;
    /// <summary>The ID of the user.</summary>
    public string UserId { get; set; } = string.Empty;
    /// <summary>Navigation property for the user.</summary>
    public AuthUser User { get; set; } = null!;
    /// <summary>
    /// Better-Auth membership role in the organization (owner, admin, member; NOT NULL without a default). The
    /// table's <c>created_at</c> defaults to now() and is left unmapped.
    /// </summary>
    public string Role { get; set; } = "member";
}
