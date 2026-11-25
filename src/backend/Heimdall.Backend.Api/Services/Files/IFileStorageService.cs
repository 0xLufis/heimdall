using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Heimdall.Backend.Api.Services.Files;

/// <summary>Uploads, lists, serves and deletes <see cref="StoredFile"/>s (tenant-scoped through the request context).</summary>
public interface IFileStorageService
{
    /// <summary>Stores a file for an owner after checking size, extension and content signature.</summary>
    /// <param name="replaceExisting">Replace the owner's files of this kind (one-per-owner kinds such as station models).</param>
    Task<StoredFile> SaveAsync(string kind, Guid ownerId, string? organizationId, string fileName, Stream content, string? createdBy,
        bool replaceExisting = false, CancellationToken cancellationToken = default);

    /// <summary>Metadata of the owner's files (content not loaded), newest first.</summary>
    Task<IReadOnlyList<StoredFile>> ListAsync(string kind, Guid ownerId, CancellationToken cancellationToken = default);

    /// <summary>The file with its content, or null when unknown, not the owner's, or its content fails the hash check.</summary>
    Task<StoredFile?> GetAsync(string kind, Guid ownerId, Guid fileId, CancellationToken cancellationToken = default);

    Task<bool> DeleteAsync(string kind, Guid ownerId, Guid fileId, CancellationToken cancellationToken = default);

    /// <summary>Removes every file of the owner (the owner was deleted); returns how many.</summary>
    Task<int> DeleteAllAsync(string kind, Guid ownerId, CancellationToken cancellationToken = default);
}
