namespace Heimdall.Backend.Api.Controllers.V1;

using System.Text.Json;
using System.Text.Json.Nodes;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Files;
using Heimdall.Contracts.Caching;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

/// <summary>
/// A station's 3D model (glb / gltf / stl, <see cref="StoredFilePolicy.StationModels"/>). Uploading stores it and points
/// the station's <c>metadata.model3dUrl</c> (which the station tree's <c>model3dUrl</c> resolves first) at this endpoint.
/// Writes follow the station's global-row rule: a station without an organisation is changed only in the platform scope.
/// </summary>
[ApiController]
[Route("api/v1/machine/{stationId:guid}/model")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class StationModelController : ControllerBase
{
    private const long MaxRequestBytes = 50 * 1024 * 1024 + 64 * 1024;
    /// <summary>Metadata key the station tree reads (<c>ComponentLinkResolver.ResolveModel3dUrl</c>).</summary>
    public const string MetadataKey = "model3dUrl";

    private readonly AppDbContext _db;
    private readonly IFileStorageService _files;
    private readonly ICacheService _cache;

    public StationModelController(AppDbContext db, IFileStorageService files, ICacheService cache)
    {
        _db = db;
        _files = files;
        _cache = cache;
    }

    public static string ContentUrl(Guid stationId) => $"/api/v1/machine/{stationId}/model";

    private Task<Machine?> StationAsync(Guid stationId, CancellationToken cancellationToken) =>
        _db.Machines.FirstOrDefaultAsync(m => m.Id == stationId, cancellationToken);

    /// <summary>Sets (or with null removes) <c>metadata.model3dUrl</c>, keeping the other metadata.</summary>
    private static void SetModelUrl(Machine station, string? url)
    {
        var metadata = station.Metadata == null ? new JsonObject() : JsonNode.Parse(station.Metadata.RootElement.GetRawText()) as JsonObject ?? new JsonObject();
        if (url == null) metadata.Remove(MetadataKey); else metadata[MetadataKey] = url;
        station.Metadata = JsonDocument.Parse(metadata.ToJsonString());
    }

    /// <summary>Longest model URL accepted by <see cref="SetModel3dUrl"/>.</summary>
    public const int MaxModelUrlLength = 2048;

    /// <summary>
    /// Points the station at a 3D model by URL (<c>{ model3dUrl }</c>, null clears it). Only same-origin paths are
    /// accepted (<c>/...</c>, no scheme, host, <c>//</c>, backslash or control characters), so the viewer never loads a
    /// model from another origin. The station tree returns it as <c>model3dUrl</c>.
    /// </summary>
    [HttpPut("/api/v1/machine/{stationId:guid}/model-3d")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<Model3dUrlDto>> SetModel3dUrl(Guid stationId, [FromBody] Model3dUrlDto request, CancellationToken cancellationToken)
    {
        var station = await StationAsync(stationId, cancellationToken);
        if (station == null) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        // A station without an organisation is read-only for tenants (403), like every other station write.
        TenantWriteScope.EnsureMayChange(_db, station.OrganizationId);
        var url = string.IsNullOrWhiteSpace(request?.Model3dUrl) ? null : request.Model3dUrl.Trim();
        if (url != null && !IsSameOriginPath(url))
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"model3dUrl must be a same-origin path starting with '/' (at most {MaxModelUrlLength} characters)."));
        SetModelUrl(station, url);
        await _db.SaveChangesAsync(cancellationToken);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        return Ok(new Model3dUrlDto { Model3dUrl = url });
    }

    /// <summary>True for <c>/path?query#fragment</c> on the same origin.</summary>
    public static bool IsSameOriginPath(string url) =>
        url.Length <= MaxModelUrlLength
        && url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)
        && !url.Contains('\\') && !url.Any(char.IsControl) && !url.Any(char.IsWhiteSpace)
        && Uri.TryCreate(url, UriKind.Relative, out _);

    [HttpGet("info")]
    public async Task<ActionResult<StoredFileDto>> Info(Guid stationId, CancellationToken cancellationToken)
    {
        if (await StationAsync(stationId, cancellationToken) == null) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        var file = (await _files.ListAsync(StoredFileKinds.StationModel, stationId, cancellationToken)).FirstOrDefault();
        return file == null ? NotFound() : Ok(StoredFileDto.From(file, ContentUrl(stationId)));
    }

    /// <summary>Uploads (replaces) the model: multipart/form-data, field <c>file</c>.</summary>
    [HttpPut]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<ActionResult<StoredFileDto>> Upload(Guid stationId, IFormFile? file, CancellationToken cancellationToken)
    {
        var station = await StationAsync(stationId, cancellationToken);
        if (station == null) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        // A station without an organisation is read-only for tenants (403), like every other station write.
        TenantWriteScope.EnsureMayChange(_db, station.OrganizationId);
        if (file == null) return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "A multipart field 'file' is required."));
        try
        {
            await using var stream = file.OpenReadStream();
            var stored = await _files.SaveAsync(StoredFileKinds.StationModel, stationId, station.OrganizationId, file.FileName, stream,
                User.Identity?.Name, replaceExisting: true, cancellationToken);
            SetModelUrl(station, ContentUrl(stationId));
            await _db.SaveChangesAsync(cancellationToken);
            await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
            return Ok(StoredFileDto.From(stored, ContentUrl(stationId)));
        }
        catch (StoredFileRejectedException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    /// <summary>The model file (inline, for the 3D viewer).</summary>
    [HttpGet]
    public async Task<IActionResult> Download(Guid stationId, CancellationToken cancellationToken)
    {
        if (await StationAsync(stationId, cancellationToken) == null) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        var meta = (await _files.ListAsync(StoredFileKinds.StationModel, stationId, cancellationToken)).FirstOrDefault();
        var file = meta == null ? null : await _files.GetAsync(StoredFileKinds.StationModel, stationId, meta.Id, cancellationToken);
        if (file == null) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.ETag = $"\"{file.Sha256}\"";
        return File(file.Content, file.ContentType);
    }

    [HttpDelete]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> Delete(Guid stationId, CancellationToken cancellationToken)
    {
        var station = await StationAsync(stationId, cancellationToken);
        if (station == null) return NotFound(new ApiError(ErrorCode.None, "Station not found."));
        // A station without an organisation is read-only for tenants (403), like every other station write.
        TenantWriteScope.EnsureMayChange(_db, station.OrganizationId);
        var meta = (await _files.ListAsync(StoredFileKinds.StationModel, stationId, cancellationToken)).FirstOrDefault();
        if (meta == null) return NotFound();
        await _files.DeleteAsync(StoredFileKinds.StationModel, stationId, meta.Id, cancellationToken);
        SetModelUrl(station, null);
        await _db.SaveChangesAsync(cancellationToken);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        return NoContent();
    }
}
