namespace Heimdall.Backend.Api.Services.Inventory;

using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Dtos;

/// <summary>
/// The parts registry (every inventory item except stations) a page at a time: filtered, sorted and
/// counted in the database, with a keyset cursor, so the registry page never loads the whole inventory.
/// Runs on the request's tenant-filtered context.
/// </summary>
public interface IInventoryRegistryService
{
    /// <summary>
    /// One page of <paramref name="query"/>. Throws <see cref="InventoryRegistryQueryException"/> for an
    /// unknown sort / direction / filter value or a cursor that does not belong to this sort.
    /// </summary>
    Task<InventoryRegistryPageDto> GetPageAsync(InventoryRegistryQuery query, CancellationToken cancellationToken = default);
}
