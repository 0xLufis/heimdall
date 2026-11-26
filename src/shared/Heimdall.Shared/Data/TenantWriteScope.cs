namespace Heimdall.Shared.Data;

/// <summary>
/// Write rules for organisation-owned catalogue rows (delegation and component recipes, technician rules,
/// absences, personnel groups): a tenant creates rows only for its own organisation and changes or deletes
/// only its organisation's rows; rows without an organisation (global) are changed only in the platform
/// scope (<see cref="AppDbContext.CurrentOrganizationId"/> null = platform administrator).
/// </summary>
public static class TenantWriteScope
{
    /// <summary>The tenant scope of a user without an organisation (<c>TenantScopeMiddleware.NoOrganizationSentinel</c>).</summary>
    public const string NoOrganizationScope = "__heimdall_no_organization__";

    /// <summary>
    /// The organisation a new row gets: the tenant's own, or (platform scope) <paramref name="requested"/>.
    /// Throws <see cref="TenantWriteDeniedException"/> for a tenant user without an organisation.
    /// </summary>
    public static string? OwnerForNewRow(AppDbContext db, string? requested = null)
    {
        var scope = db.CurrentOrganizationId;
        if (scope == null) return string.IsNullOrWhiteSpace(requested) ? null : requested.Trim();
        if (scope == NoOrganizationScope) throw new TenantWriteDeniedException("Your account has no organisation; nothing can be created for it.");
        return scope;
    }

    /// <summary>Throws <see cref="TenantWriteDeniedException"/> unless the scope may change a row of <paramref name="rowOrganizationId"/>.</summary>
    public static void EnsureMayChange(AppDbContext db, string? rowOrganizationId) => EnsureMayChange(db.CurrentOrganizationId, rowOrganizationId);

    /// <summary>
    /// <see cref="EnsureMayChange(AppDbContext, string?)"/> for code that holds the request's tenant scope instead of a
    /// scoped context (null = platform scope, <see cref="NoOrganizationScope"/> = a user without an organisation).
    /// </summary>
    public static void EnsureMayChange(string? scope, string? rowOrganizationId)
    {
        if (scope == null) return;
        if (string.IsNullOrEmpty(rowOrganizationId))
        {
            throw new TenantWriteDeniedException("Global entries (without an organisation) are read-only for organisation users; only platform administrators change them.");
        }
        if (rowOrganizationId != scope)
        {
            throw new TenantWriteDeniedException("The entry belongs to another organisation.");
        }
    }
}

/// <summary>A tenant tried to change a row it may only read (global or another organisation's). Answered with 403.</summary>
public sealed class TenantWriteDeniedException(string message) : UnauthorizedAccessException(message);
