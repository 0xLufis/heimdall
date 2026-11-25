namespace Heimdall.Backend.Api.Dtos;

using System;

public class DiagnosticSnapshotSummaryDto
{
    public Guid Id { get; set; }
    public Guid ClientPcId { get; set; }
    public string Hostname { get; set; } = string.Empty;
    public string? MachineIdentifier { get; set; }
    public string CapturedByUserId { get; set; } = string.Empty;
    public string? CapturedByUserName { get; set; }
    public DateTimeOffset CapturedAtUtc { get; set; }
    public string PayloadHashSha256 { get; set; } = string.Empty;
    public int PayloadSizeBytes { get; set; }

    /// <summary>The summary of <paramref name="s"/> (payload size in UTF-8 bytes, without the payload).</summary>
    public static DiagnosticSnapshotSummaryDto From(Heimdall.Shared.Entities.DiagnosticSnapshot s) => Fill(new DiagnosticSnapshotSummaryDto(), s);

    private protected static T Fill<T>(T dto, Heimdall.Shared.Entities.DiagnosticSnapshot s) where T : DiagnosticSnapshotSummaryDto
    {
        dto.Id = s.Id;
        dto.ClientPcId = s.ClientPcId;
        dto.Hostname = s.Hostname;
        dto.MachineIdentifier = s.MachineIdentifier;
        dto.CapturedByUserId = s.CapturedByUserId;
        dto.CapturedByUserName = s.CapturedByUserName;
        dto.CapturedAtUtc = s.CapturedAtUtc;
        dto.PayloadHashSha256 = s.PayloadHashSha256;
        dto.PayloadSizeBytes = System.Text.Encoding.UTF8.GetByteCount(s.SnapshotPayloadJson);
        return dto;
    }
}

public class DiagnosticSnapshotDetailDto : DiagnosticSnapshotSummaryDto
{
    public string SnapshotPayloadJson { get; set; } = string.Empty;

    /// <summary>The snapshot with its payload.</summary>
    public static new DiagnosticSnapshotDetailDto From(Heimdall.Shared.Entities.DiagnosticSnapshot s)
    {
        var dto = Fill(new DiagnosticSnapshotDetailDto(), s);
        dto.SnapshotPayloadJson = s.SnapshotPayloadJson;
        return dto;
    }
}

