using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Global search over stations, controllers, tickets, users and inventory.
/// Stations, controllers, tickets and inventory are limited to the caller's organization by the
/// tenant-scoped <see cref="AppDbContext"/>. The user directory is global: every signed-in caller
/// finds every user (name, e-mail, role), across organizations.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class SearchController : ControllerBase
{
    private readonly IGlobalSearchService _search;

    /// <remarks><paramref name="authorization"/> is no longer consulted (the user directory used to be
    /// limited to administration policies); it stays in the signature for existing callers.</remarks>
    public SearchController(AppDbContext db, IAuthorizationService? authorization = null, IGlobalSearchService? search = null)
    {
        _search = search ?? new GlobalSearchService(db);
    }

    /// <summary>
    /// Searches the requested entity kinds for <paramref name="q"/>.
    /// </summary>
    /// <param name="q">Free text; every whitespace-separated token has to match. At least two characters.</param>
    /// <param name="kinds">Comma-separated subset of stations, controllers, tickets, users, inventory. Default: all.</param>
    /// <param name="limit">Maximum hits per kind (1-50, default 6).</param>
    /// <param name="offset">Hits to skip per kind (0-500): the next page of "show all" is <c>offset + limit</c>; <c>paging.&lt;kind&gt;.hasMore</c> says whether it exists.</param>
    /// <param name="filters">
    /// Inventory filter tags: <c>manufacturer:Siemens|Festo,status:InStorage,itemType:HardwareComponent,condition:New</c>
    /// (OR within a key, AND across keys). With filters the inventory kind also answers without <paramref name="q"/>.
    /// </param>
    [HttpGet]
    public async Task<ActionResult<GlobalSearchResponse>> Search(
        [FromQuery] string? q,
        [FromQuery] string? kinds = null,
        [FromQuery] int? limit = null,
        [FromQuery] string? filters = null,
        [FromQuery] int? offset = null,
        CancellationToken cancellationToken = default)
    {
        var inventoryFilters = InventorySearchFilters.Parse(filters, out var filterError);
        if (inventoryFilters == null) return BadRequest(new { error = filterError });

        List<string>? requestedKinds = null;
        if (!string.IsNullOrWhiteSpace(kinds))
        {
            requestedKinds = new List<string>();
            foreach (var raw in kinds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var kind = SearchKinds.Normalize(raw);
                if (kind == null)
                {
                    return BadRequest(new { error = $"Unknown search kind '{raw}'. Valid kinds: {string.Join(", ", SearchKinds.All)}." });
                }
                if (!requestedKinds.Contains(kind)) requestedKinds.Add(kind);
            }
        }

        var response = await _search.SearchAsync(new GlobalSearchQuery
        {
            Text = q,
            Kinds = requestedKinds,
            Limit = limit ?? GlobalSearchService.DefaultLimit,
            Offset = offset ?? 0,
            // The user directory is open to every signed-in user ([Authorize] keeps anonymous callers out).
            CanSearchUsers = User?.Identity?.IsAuthenticated == true,
            InventoryFilters = inventoryFilters
        }, cancellationToken);

        return Ok(response);
    }
}
