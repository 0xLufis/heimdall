using Heimdall.Shared.Entities;

namespace Heimdall.Infrastructure.Services;

/// <summary>An identifier reserved from a template's counter: the formatted identifier and the number.</summary>
public sealed record AssetTemplateIdentifier(string Identifier, int Counter);

/// <summary>
/// Asset templates as the origin of inventory items: finding the template a part is logged from and
/// numbering its instances (<see cref="InventoryAssetTemplate.IdentifierPattern"/>, <c>IPC-{number}</c>).
/// Lookups go through the request's (tenant-filtered) context.
/// </summary>
public interface IAssetTemplateNumbering
{
    /// <summary>
    /// The visible template with the catalogue key <paramref name="keyOrId"/> (the caller's own before a shared
    /// one with the same key), or with that row id when it is a GUID; null when none is visible.
    /// </summary>
    Task<InventoryAssetTemplate?> FindAsync(string keyOrId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reserves the next instance number of template <paramref name="templateId"/>: on PostgreSQL one atomic
    /// <c>UPDATE ... SET sequential_counter = sequential_counter + 1 RETURNING</c> that joins the caller's open
    /// transaction (rolled back with it); on providers without SQL the tracked counter is incremented and
    /// saved by the caller's next <c>SaveChanges</c>. Null when the template does not exist.
    /// </summary>
    Task<AssetTemplateIdentifier?> ReserveAsync(Guid templateId, CancellationToken cancellationToken = default);
}
