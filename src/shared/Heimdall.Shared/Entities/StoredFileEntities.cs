using System.ComponentModel.DataAnnotations;

namespace Heimdall.Shared.Entities;

/// <summary>
/// A file uploaded to Heimdall (<c>stored_files</c>): ticket attachments, station 3D models. Content is kept in the
/// database (backed up and replicated with it, shared by every backend instance); queries that list files project
/// the metadata only. <see cref="Sha256"/> is checked when the content is served.
/// </summary>
public class StoredFile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>What the file belongs to (<see cref="StoredFileKinds"/>).</summary>
    [MaxLength(32)]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Id of the owning entity (ticket, station).</summary>
    public Guid OwnerId { get; set; }

    /// <summary>Organization of the owner (tenant filter); null for global owners.</summary>
    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    /// <summary>Sanitised original file name (no path).</summary>
    [MaxLength(255)]
    public string FileName { get; set; } = string.Empty;

    [MaxLength(128)]
    public string ContentType { get; set; } = "application/octet-stream";

    public long SizeBytes { get; set; }

    /// <summary>Lower-case hex SHA-256 of <see cref="Content"/>.</summary>
    [MaxLength(64)]
    public string Sha256 { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public byte[] Content { get; set; } = Array.Empty<byte>();

    [MaxLength(255)]
    public string? CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Values of <see cref="StoredFile.Kind"/>.</summary>
public static class StoredFileKinds
{
    public const string TicketAttachment = "ticket-attachment";
    public const string StationModel = "station-model";
}
