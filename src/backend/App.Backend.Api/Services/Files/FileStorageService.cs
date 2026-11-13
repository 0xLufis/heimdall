namespace App.Backend.Api.Services.Files;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>Size and type limits of one <see cref="StoredFile.Kind"/>.</summary>
/// <param name="MaxBytes">Largest accepted file.</param>
/// <param name="MaxFilesPerOwner">Most files one owner (ticket, station) may hold.</param>
/// <param name="AllowedTypes">File extension (lower case, with dot) -> content type served.</param>
public sealed record StoredFilePolicy(long MaxBytes, int MaxFilesPerOwner, IReadOnlyDictionary<string, string> AllowedTypes)
{
    /// <summary>Ticket attachments: photos, PDFs, logs and exports, 10 MB each, 20 per ticket.</summary>
    public static readonly StoredFilePolicy TicketAttachments = new(10 * 1024 * 1024, 20, new Dictionary<string, string>
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".pdf"] = "application/pdf",
        [".txt"] = "text/plain",
        [".log"] = "text/plain",
        [".csv"] = "text/csv",
        [".json"] = "application/json"
    });

    /// <summary>Station 3D models: binary glTF, glTF JSON or STL, 50 MB, one per station.</summary>
    public static readonly StoredFilePolicy StationModels = new(50 * 1024 * 1024, 1, new Dictionary<string, string>
    {
        [".glb"] = "model/gltf-binary",
        [".gltf"] = "model/gltf+json",
        [".stl"] = "model/stl"
    });

    public static StoredFilePolicy For(string kind) => kind switch
    {
        StoredFileKinds.TicketAttachment => TicketAttachments,
        StoredFileKinds.StationModel => StationModels,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown stored file kind.")
    };
}

/// <summary>Why an upload was refused (maps to 400 / 413 / 409).</summary>
public sealed class StoredFileRejectedException : Exception
{
    public int StatusCode { get; }

    public StoredFileRejectedException(int statusCode, string message) : base(message) => StatusCode = statusCode;
}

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

/// <inheritdoc />
public sealed class FileStorageService : IFileStorageService
{
    /// <summary>Longest file name kept.</summary>
    public const int MaxFileNameLength = 200;

    private readonly AppDbContext _db;
    private readonly ILogger<FileStorageService> _logger;

    public FileStorageService(AppDbContext db, ILogger<FileStorageService> logger)
    {
        _db = db;
        _logger = logger;
    }

    public async Task<StoredFile> SaveAsync(string kind, Guid ownerId, string? organizationId, string fileName, Stream content, string? createdBy,
        bool replaceExisting = false, CancellationToken cancellationToken = default)
    {
        var policy = StoredFilePolicy.For(kind);
        var safeName = SanitizeFileName(fileName);
        var extension = Path.GetExtension(safeName).ToLowerInvariant();
        if (!policy.AllowedTypes.TryGetValue(extension, out var contentType))
        {
            throw new StoredFileRejectedException(400, $"File type '{extension}' is not allowed; allowed: {string.Join(", ", policy.AllowedTypes.Keys)}.");
        }

        var bytes = await ReadBoundedAsync(content, policy.MaxBytes, cancellationToken);
        if (bytes.Length == 0) throw new StoredFileRejectedException(400, "The file is empty.");
        if (!MatchesSignature(extension, bytes))
        {
            throw new StoredFileRejectedException(400, $"The content does not look like a {extension} file.");
        }

        var existing = await _db.StoredFiles.Where(f => f.Kind == kind && f.OwnerId == ownerId).Select(f => f.Id).ToListAsync(cancellationToken);
        if (replaceExisting)
        {
            _db.StoredFiles.RemoveRange(existing.Select(id => new StoredFile { Id = id }));
        }
        else if (existing.Count >= policy.MaxFilesPerOwner)
        {
            throw new StoredFileRejectedException(409, $"At most {policy.MaxFilesPerOwner} files are allowed here.");
        }

        var file = new StoredFile
        {
            Kind = kind,
            OwnerId = ownerId,
            OrganizationId = organizationId,
            FileName = safeName,
            ContentType = contentType,
            SizeBytes = bytes.Length,
            Sha256 = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(),
            Content = bytes,
            CreatedBy = createdBy,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.StoredFiles.Add(file);
        await _db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Stored {Kind} {FileName} ({Size} bytes, {Sha256}) for {OwnerId} by {User}", kind, safeName, bytes.Length, file.Sha256, ownerId, createdBy);
        // Detach so a later SaveChanges on the same (request) context never touches the row again.
        _db.Entry(file).State = EntityState.Detached;
        return WithoutContent(file);
    }

    public async Task<IReadOnlyList<StoredFile>> ListAsync(string kind, Guid ownerId, CancellationToken cancellationToken = default) =>
        await _db.StoredFiles.AsNoTracking()
            .Where(f => f.Kind == kind && f.OwnerId == ownerId)
            .OrderByDescending(f => f.CreatedAt)
            .Select(f => new StoredFile
            {
                Id = f.Id, Kind = f.Kind, OwnerId = f.OwnerId, OrganizationId = f.OrganizationId, FileName = f.FileName,
                ContentType = f.ContentType, SizeBytes = f.SizeBytes, Sha256 = f.Sha256, CreatedBy = f.CreatedBy, CreatedAt = f.CreatedAt
            })
            .ToListAsync(cancellationToken);

    private static StoredFile WithoutContent(StoredFile f) => new()
    {
        Id = f.Id, Kind = f.Kind, OwnerId = f.OwnerId, OrganizationId = f.OrganizationId, FileName = f.FileName,
        ContentType = f.ContentType, SizeBytes = f.SizeBytes, Sha256 = f.Sha256, CreatedBy = f.CreatedBy, CreatedAt = f.CreatedAt
    };

    public async Task<StoredFile?> GetAsync(string kind, Guid ownerId, Guid fileId, CancellationToken cancellationToken = default)
    {
        var file = await _db.StoredFiles.AsNoTracking().FirstOrDefaultAsync(f => f.Id == fileId && f.Kind == kind && f.OwnerId == ownerId, cancellationToken);
        if (file == null) return null;
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(file.Content)), file.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogError("Stored file {FileId} does not match its SHA-256; refusing to serve it.", fileId);
            return null;
        }
        return file;
    }

    public async Task<bool> DeleteAsync(string kind, Guid ownerId, Guid fileId, CancellationToken cancellationToken = default)
    {
        var exists = await _db.StoredFiles.AnyAsync(f => f.Id == fileId && f.Kind == kind && f.OwnerId == ownerId, cancellationToken);
        if (!exists) return false;
        _db.StoredFiles.Remove(new StoredFile { Id = fileId });
        await _db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<int> DeleteAllAsync(string kind, Guid ownerId, CancellationToken cancellationToken = default)
    {
        var ids = await _db.StoredFiles.Where(f => f.Kind == kind && f.OwnerId == ownerId).Select(f => f.Id).ToListAsync(cancellationToken);
        if (ids.Count == 0) return 0;
        _db.StoredFiles.RemoveRange(ids.Select(id => new StoredFile { Id = id }));
        await _db.SaveChangesAsync(cancellationToken);
        return ids.Count;
    }

    /// <summary>File name without directories, control characters or quotes, at most <see cref="MaxFileNameLength"/> characters.</summary>
    public static string SanitizeFileName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? string.Empty).Replace('\\', '/'));
        var cleaned = new string(name.Where(c => !char.IsControl(c) && c is not ('"' or '/' or '\\' or ':' or '*' or '?' or '<' or '>' or '|')).ToArray()).Trim();
        if (cleaned.Length > MaxFileNameLength)
        {
            var extension = Path.GetExtension(cleaned);
            cleaned = cleaned[..(MaxFileNameLength - extension.Length)] + extension;
        }
        return string.IsNullOrWhiteSpace(cleaned) || cleaned.StartsWith('.') ? "file" + cleaned : cleaned;
    }

    private static async Task<byte[]> ReadBoundedAsync(Stream content, long maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > maxBytes)
            {
                throw new StoredFileRejectedException(413, $"The file exceeds {maxBytes / (1024 * 1024)} MB.");
            }
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>Magic-number check for binary types; text types must be UTF-8 without NUL bytes.</summary>
    public static bool MatchesSignature(string extension, byte[] bytes)
    {
        static bool StartsWith(byte[] data, params byte[] prefix) => data.Length >= prefix.Length && data.AsSpan(0, prefix.Length).SequenceEqual(prefix);
        return extension switch
        {
            ".png" => StartsWith(bytes, 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A),
            ".jpg" or ".jpeg" => StartsWith(bytes, 0xFF, 0xD8, 0xFF),
            ".gif" => StartsWith(bytes, (byte)'G', (byte)'I', (byte)'F', (byte)'8'),
            ".webp" => bytes.Length >= 12 && StartsWith(bytes, (byte)'R', (byte)'I', (byte)'F', (byte)'F') && bytes.AsSpan(8, 4).SequenceEqual("WEBP"u8),
            ".pdf" => StartsWith(bytes, (byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)'-'),
            ".glb" => StartsWith(bytes, (byte)'g', (byte)'l', (byte)'T', (byte)'F'),
            // STL: binary (80-byte header + triangle count) or ASCII "solid"; binary STL has no magic number.
            ".stl" => bytes.Length >= 84 || (IsText(bytes) && Encoding.UTF8.GetString(bytes).TrimStart().StartsWith("solid", StringComparison.OrdinalIgnoreCase)),
            ".gltf" or ".json" => IsText(bytes) && Encoding.UTF8.GetString(bytes).TrimStart().StartsWith('{'),
            ".txt" or ".log" or ".csv" => IsText(bytes),
            _ => false
        };
    }

    private static bool IsText(byte[] bytes)
    {
        if (bytes.AsSpan().IndexOf((byte)0) >= 0) return false;
        try
        {
            _ = new UTF8Encoding(false, true).GetString(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }
}
