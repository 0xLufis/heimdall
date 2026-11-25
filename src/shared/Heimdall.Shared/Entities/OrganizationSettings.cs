using System.ComponentModel.DataAnnotations;
using Heimdall.Shared.Time;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Backend-owned settings of an organisation (<c>auth.organization</c> itself belongs to Better-Auth and
/// its migrations). One row per organisation that changed a setting; an organisation without a row has
/// the defaults.
/// </summary>
public class OrganizationSettings
{
    /// <summary>Id of the organisation (<c>auth.organization.id</c>).</summary>
    [Key, MaxLength(128)]
    public string OrganizationId { get; set; } = string.Empty;

    /// <summary>IANA time zone of the plant; <see cref="OrganizationTimeZones.DefaultId"/> (UTC) by default.</summary>
    [Required, MaxLength(OrganizationTimeZones.MaxIdLength)]
    public string TimeZone { get; set; } = OrganizationTimeZones.DefaultId;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    [MaxLength(256)]
    public string? UpdatedBy { get; set; }
}
