namespace Heimdall.Shared.Entities;

/// <summary>
/// An organization-scoped catalogue row addressed by a key that is unique per organization (null organization =
/// shared by every organization): the parts-inventory suppliers, asset templates and spare-part policies.
/// </summary>
public interface ITenantCatalogueEntry
{
    Guid Id { get; }

    string? OrganizationId { get; set; }

    string Key { get; set; }

    DateTimeOffset UpdatedAt { get; set; }
}
