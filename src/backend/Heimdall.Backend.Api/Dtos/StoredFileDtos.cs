namespace Heimdall.Backend.Api.Dtos;

using Heimdall.Shared.Entities;

/// <summary>Metadata of a stored file (ticket attachment, station model); the content is fetched from <see cref="Url"/>.</summary>
public sealed class StoredFileDto
{
    public Guid Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string ContentType { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    /// <summary>Lower-case hex SHA-256 of the content.</summary>
    public string Sha256 { get; set; } = string.Empty;
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    /// <summary>Backend path that serves the content.</summary>
    public string Url { get; set; } = string.Empty;

    public static StoredFileDto From(StoredFile file, string url) => new()
    {
        Id = file.Id,
        FileName = file.FileName,
        ContentType = file.ContentType,
        SizeBytes = file.SizeBytes,
        Sha256 = file.Sha256,
        CreatedBy = file.CreatedBy,
        CreatedAt = file.CreatedAt,
        Url = url
    };
}

/// <summary>Body and answer of <c>PUT api/v1/machine/{id}/model-3d</c>.</summary>
public sealed class Model3dUrlDto
{
    /// <summary>Same-origin path of the model, or null to clear it.</summary>
    public string? Model3dUrl { get; set; }
}
