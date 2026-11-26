namespace Heimdall.Backend.Api.Controllers.V1;

using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services.Files;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Files attached to a maintenance ticket (photos, PDFs, logs). Visible to whoever sees the ticket; adding and
/// removing needs <see cref="AuthorizationPolicies.MaintenanceOperations"/>. Limits: <see cref="StoredFilePolicy.TicketAttachments"/>.
/// </summary>
[ApiController]
[Route("api/v1/tickets/{ticketId:guid}/attachments")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public class TicketAttachmentController : ControllerBase
{
    /// <summary>Request body limit: the largest attachment plus multipart overhead.</summary>
    private const long MaxRequestBytes = 10 * 1024 * 1024 + 64 * 1024;

    private readonly IMaintenanceTicketRepository _tickets;
    private readonly IFileStorageService _files;

    public TicketAttachmentController(IMaintenanceTicketRepository tickets, IFileStorageService files)
    {
        _tickets = tickets;
        _files = files;
    }

    private static string ContentUrl(Guid ticketId, Guid fileId) => $"/api/v1/tickets/{ticketId}/attachments/{fileId}";

    private NotFoundObjectResult TicketNotFound() => NotFound(new ApiError(ErrorCode.TicketNotFound));

    [HttpGet]
    public async Task<ActionResult<IEnumerable<StoredFileDto>>> List(Guid ticketId, CancellationToken cancellationToken)
    {
        if (await _tickets.GetByIdAsync(ticketId) == null) return TicketNotFound();
        var files = await _files.ListAsync(StoredFileKinds.TicketAttachment, ticketId, cancellationToken);
        return Ok(files.Select(f => StoredFileDto.From(f, ContentUrl(ticketId, f.Id))));
    }

    /// <summary>Uploads one file (multipart/form-data, field <c>file</c>).</summary>
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<ActionResult<StoredFileDto>> Upload(Guid ticketId, IFormFile? file, CancellationToken cancellationToken)
    {
        var ticket = await _tickets.GetByIdAsync(ticketId);
        if (ticket == null) return TicketNotFound();
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(TenantScopeMiddleware.RequestScope(HttpContext), ticket.OrganizationId);
        if (file == null) return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "A multipart field 'file' is required."));
        try
        {
            await using var stream = file.OpenReadStream();
            var stored = await _files.SaveAsync(StoredFileKinds.TicketAttachment, ticketId, ticket.OrganizationId, file.FileName, stream,
                User.Identity?.Name, cancellationToken: cancellationToken);
            return Created(ContentUrl(ticketId, stored.Id), StoredFileDto.From(stored, ContentUrl(ticketId, stored.Id)));
        }
        catch (StoredFileRejectedException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    /// <summary>The attachment's content, always as a download (<c>Content-Disposition: attachment</c>).</summary>
    [HttpGet("{fileId:guid}")]
    public async Task<IActionResult> Download(Guid ticketId, Guid fileId, CancellationToken cancellationToken)
    {
        if (await _tickets.GetByIdAsync(ticketId) == null) return TicketNotFound();
        var file = await _files.GetAsync(StoredFileKinds.TicketAttachment, ticketId, fileId, cancellationToken);
        if (file == null) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpDelete("{fileId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> Delete(Guid ticketId, Guid fileId, CancellationToken cancellationToken)
    {
        var ticket = await _tickets.GetByIdAsync(ticketId);
        if (ticket == null) return TicketNotFound();
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(TenantScopeMiddleware.RequestScope(HttpContext), ticket.OrganizationId);
        return await _files.DeleteAsync(StoredFileKinds.TicketAttachment, ticketId, fileId, cancellationToken) ? NoContent() : NotFound();
    }
}
