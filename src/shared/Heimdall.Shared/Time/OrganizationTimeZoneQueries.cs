using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Shared.Time;

/// <summary>Reads of <c>organization_settings.time_zone</c> shared by the API, the Lua scheduler and the escalation overview.</summary>
public static class OrganizationTimeZoneQueries
{
    /// <summary>The id the organisation chose, or null when it has none (or <paramref name="organizationId"/> is empty).</summary>
    public static async Task<string?> FindOrganizationTimeZoneIdAsync(this AppDbContext db, string? organizationId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(organizationId)) return null;
        var stored = await db.OrganizationSettings.AsNoTracking()
            .Where(s => s.OrganizationId == organizationId)
            .Select(s => s.TimeZone)
            .FirstOrDefaultAsync(cancellationToken);
        return OrganizationTimeZones.Normalize(stored);
    }

    /// <summary>The organisation's zone id; <see cref="OrganizationTimeZones.DefaultId"/> (UTC) when it has none.</summary>
    public static async Task<string> GetOrganizationTimeZoneIdAsync(this AppDbContext db, string? organizationId, CancellationToken cancellationToken = default) =>
        await db.FindOrganizationTimeZoneIdAsync(organizationId, cancellationToken) ?? OrganizationTimeZones.DefaultId;
}
