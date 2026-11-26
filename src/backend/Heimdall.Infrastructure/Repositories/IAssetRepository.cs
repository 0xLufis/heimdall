using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Entities;

namespace Heimdall.Infrastructure.Repositories;

public interface IAssetRepository
{
    Task<List<BaseInventoryItem>> GetInventoryTreeAsync();
    Task<BaseInventoryItem?> GetByIdAsync(Guid id);
    Task<List<string>> GetSearchKeysAsync();
    Task<List<BaseInventoryItem>> SearchAsync(string? query, int limit);
    Task<List<ResponsibleTeam>> GetTeamsAsync();
    Task<List<Manufacturer>> GetManufacturersAsync();
    Task<List<Supplier>> GetSuppliersAsync();
    Task<List<Machine>> GetMachinesAsync();
    Task<List<ClientPc>> GetClientPcsAsync();
    Task<BaseInventoryItem> CreateAsync(BaseInventoryItem item);
    Task<Manufacturer> GetOrCreateManufacturerAsync(string nameOrId);
    Task<Supplier> GetOrCreateSupplierAsync(string nameOrId);
    /// <summary>Whether a manufacturer with this id exists (shared reference data, not tenant-scoped).</summary>
    Task<bool> ManufacturerExistsAsync(Guid id);
    /// <summary>Whether a supplier with this id exists (shared reference data, not tenant-scoped).</summary>
    Task<bool> SupplierExistsAsync(Guid id);
    Task<bool> DeleteAsync(Guid id);
    Task<int> GetCountAsync();
    Task<int> GetAuthUsersCountAsync();
    Task<List<BaseInventoryItem>> GetPartsAsync();
    Task<List<BaseInventoryItem>> GetStockAsync();
    Task<StationComponentTreeDto?> GetStationComponentTreeAsync(Guid stationId);
    Task<StationComponentTreeDto?> GetStationComponentTreeAsync(string stationIdentifier);
    Task<InventoryFilterResultDto> FilterInventoryAsync(InventoryFilterRequest request, CancellationToken cancellationToken = default);
    Task<BaseInventoryItem?> UpdateAsync(BaseInventoryItem item);
}
