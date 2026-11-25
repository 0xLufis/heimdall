using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Heimdall.Contracts.Sanitization;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Represents a security or system event reported by an Agent.
/// </summary>
[Table("agent_events")]
public class AgentEvent
{
    /// <summary>Unique identifier for the event.</summary>
    public Guid Id { get; set; }
    /// <summary>The ID of the Client PC that reported the event.</summary>
    public Guid ClientPcId { get; set; }
    /// <summary>The source of the event (e.g., "System", "Agent", "Security").</summary>
    public string Source { get; set; } = string.Empty;
    /// <summary>The detailed event message.</summary>
    public string Message { get; set; } = string.Empty;
    /// <summary>The severity level (Information, Warning, Error, Critical).</summary>
    public string Level { get; set; } = string.Empty;
    /// <summary>The UTC timestamp when the event occurred.</summary>
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    /// <summary>Optional organization or plant floor assignment for multi-tenant scoping.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }
    /// <summary>The agent's event id (de-duplication key of lifecycle reports); null for events without one.</summary>
    [MaxLength(200)]
    public string? EventId { get; set; }
    /// <summary>Lifecycle phase (started, online, stopping, connection_lost) of an <c>AgentLifecycle</c> event.</summary>
    [MaxLength(32)]
    public string? Phase { get; set; }
    /// <summary>Agent session (process run) of an <c>AgentLifecycle</c> event.</summary>
    [MaxLength(100)]
    public string? SessionId { get; set; }
    /// <summary>The event's JSON payload (lifecycle report: previous-run classification, stop reason, versions ...).</summary>
    public string? PayloadJson { get; set; }
}

/// <summary>
/// Post-mortem crash report an edge agent's supervisor delivers after it restarts
/// (<c>POST /api/v1/DiagnosticSnapshot/crash-telemetry</c>). Kept for forensic analysis; read with
/// <c>GET /api/v1/DiagnosticSnapshot/crash-reports</c>.
/// </summary>
[Table("agent_crash_reports")]
public class AgentCrashReport
{
    /// <summary>Longest stack trace / environment text stored; longer values are truncated.</summary>
    public const int MaxTextLength = 32 * 1024;

    /// <summary>Unique identifier of the report.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    /// <summary>The reporting client PC when it could be matched by machine identifier or hostname.</summary>
    public Guid? ClientPcId { get; set; }
    /// <summary>Machine identifier sent by the agent.</summary>
    [MaxLength(128)]
    public string MachineIdentifier { get; set; } = string.Empty;
    /// <summary>Hostname sent by the agent.</summary>
    [MaxLength(255)]
    public string Hostname { get; set; } = string.Empty;
    /// <summary>When the agent recorded the crash.</summary>
    public DateTimeOffset CrashedAtUtc { get; set; }
    /// <summary>When the backend stored the report.</summary>
    public DateTimeOffset ReceivedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>Process exit code.</summary>
    public int ExitCode { get; set; }
    /// <summary>Crash reason (e.g. unhandled exception, memory limit).</summary>
    [MaxLength(1000)]
    public string Reason { get; set; } = string.Empty;
    /// <summary>Exception type name, when the crash was an exception.</summary>
    [MaxLength(512)]
    public string? ExceptionType { get; set; }
    /// <summary>Stack trace (truncated to <see cref="MaxTextLength"/>).</summary>
    public string? StackTrace { get; set; }
    /// <summary>Working set at the time of the crash, in bytes.</summary>
    public long WorkingSetBytes { get; set; }
    /// <summary>Thread count at the time of the crash.</summary>
    public int ThreadCount { get; set; }
    /// <summary>Environment summary sent by the agent (truncated to <see cref="MaxTextLength"/>).</summary>
    public string? EnvironmentInfo { get; set; }
    /// <summary>Organisation of the matched client PC (multi-tenant scoping).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }
}

/// <summary>
/// Represents a command queued to be sent to a specific Agent.
/// </summary>
[Table("queued_agent_commands")]
public class QueuedAgentCommand
{
    /// <summary>Unique identifier for the command.</summary>
    public Guid Id { get; set; }
    /// <summary>The target Client PC for the command.</summary>
    public Guid ClientPcId { get; set; }
    /// <summary>Optional organization or plant floor assignment for multi-tenant scoping.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }
    /// <summary>The type of command (e.g., "UPDATE_CONFIG", "RESTART").</summary>
    public string Type { get; set; } = string.Empty;
    /// <summary>The command payload (usually a JSON string).</summary>
    public string Payload { get; set; } = string.Empty;
    /// <summary>
    /// Legacy payload-only signature (version 1), kept while the compatibility window is open
    /// (<c>HEIMDALL_LEGACY_COMMAND_SIGNATURES</c>); null otherwise.
    /// </summary>
    public string? Signature { get; set; }
    /// <summary>Signature over the command envelope (<c>CommandEnvelope.Canonicalize</c>); null when the command is unsigned.</summary>
    public string? EnvelopeSignature { get; set; }
    /// <summary>Single-use nonce of the envelope (hex).</summary>
    [MaxLength(64)]
    public string? Nonce { get; set; }
    /// <summary>Machine identifier of the agent the envelope is bound to.</summary>
    [MaxLength(128)]
    public string? TargetMachineIdentifier { get; set; }
    /// <summary>After this instant the command is neither delivered nor accepted by the agent.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
    /// <summary>Timestamp when the command was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>
    /// Whether the command left the queue: handed to the agent in a system-info response
    /// (<see cref="DeliveredAt"/> set) or dropped because it had expired (<see cref="Result"/> =
    /// <see cref="ExpiredResult"/>). The agent reports what it did with it afterwards (<see cref="Result"/>).
    /// </summary>
    public bool IsProcessed { get; set; }
    /// <summary>Who queued the command (user name); null for commands the backend queued on its own.</summary>
    [MaxLength(255)]
    public string? CreatedBy { get; set; }
    /// <summary>When the command was handed to the agent; null while queued, when dropped, and for rows older than this column.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }
    /// <summary>
    /// Outcome note: <see cref="ExpiredResult"/> when the command expired before the agent fetched it;
    /// "completed: …" / "failed: …" with the agent's message once the agent reported executing, failing or
    /// rejecting it (<see cref="AgentOutcome"/>); null while nothing is known.
    /// </summary>
    [MaxLength(255)]
    public string? Result { get; set; }

    /// <summary><see cref="Result"/> of a command that expired before delivery.</summary>
    public const string ExpiredResult = "expired";

    /// <summary>Prefix of <see cref="Result"/> for a command the agent reported executed.</summary>
    public const string CompletedResultPrefix = "completed: ";

    /// <summary>Prefix of <see cref="Result"/> for a command the agent reported failed or rejected.</summary>
    public const string FailedResultPrefix = "failed: ";

    /// <summary>
    /// The <see cref="Result"/> for an outcome the agent reported, within the column's 255 characters (never half a
    /// surrogate pair: the row could not be saved).
    /// </summary>
    public static string AgentOutcome(bool success, string? message) =>
        StringSanitizer.Truncate((success ? CompletedResultPrefix : FailedResultPrefix) + (message ?? string.Empty), 255);

    /// <summary>True when <paramref name="result"/> holds an outcome the agent reported.</summary>
    public static bool IsAgentOutcome(string? result) =>
        result != null && (result.StartsWith(CompletedResultPrefix, StringComparison.Ordinal) || result.StartsWith(FailedResultPrefix, StringComparison.Ordinal));
}

/// <summary>
/// Dead-letter quarantine storage for malformed telemetry packets, unparseable payloads, and schema validation failures.
/// Satisfies AGENTS.MD Guideline 36.
/// </summary>
[Table("malformed_telemetry_quarantine")]
public class MalformedTelemetryRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Source identifier (Hostname, MAC address, or IP).</summary>
    [MaxLength(255)]
    public string? SourceIdentifier { get; set; }

    /// <summary>Protocol or ingestion channel (e.g., "MQTT_SystemInfo_Events", "MQTT_<channel>", a quarantine channel).</summary>
    [Required, MaxLength(64)]
    public string IngestionChannel { get; set; } = string.Empty;

    /// <summary>Error reason or parsing failure message.</summary>
    [Required]
    public string ErrorReason { get; set; } = string.Empty;

    /// <summary>Raw unparsed or corrupt payload string.</summary>
    [Required]
    public string RawPayload { get; set; } = string.Empty;

    /// <summary>Optional organization ID if identifiable from metadata.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>UTC timestamp when the malformed payload was received and quarantined.</summary>
    public DateTimeOffset QuarantinedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Longest <see cref="RawPayload"/> stored (characters): 64 KiB; longer payloads keep their beginning.</summary>
    public const int MaxStoredPayloadChars = 64 * 1024;

    /// <summary>Base64 of at most the first 48 KiB of <paramref name="payload"/> (64 KiB of Base64 text).</summary>
    public static string CapPayload(byte[] payload)
    {
        int maxBytes = MaxStoredPayloadChars / 4 * 3;
        return Convert.ToBase64String(payload, 0, Math.Min(payload.Length, maxBytes));
    }

    /// <summary><paramref name="payload"/> cut to <see cref="MaxStoredPayloadChars"/> characters (never half a surrogate pair).</summary>
    public static string CapPayload(string? payload) =>
        payload == null ? string.Empty : StringSanitizer.Truncate(payload, MaxStoredPayloadChars);

    /// <summary>A note for the error reason when <see cref="CapPayload(byte[])"/> cut the payload, else empty.</summary>
    public static string TruncationNote(int payloadBytes) =>
        payloadBytes > MaxStoredPayloadChars / 4 * 3 ? $" [payload {payloadBytes} bytes, first {MaxStoredPayloadChars / 4 * 3} stored]" : string.Empty;
}

/// <summary>
/// Represents an immutable point-in-time diagnostic snapshot of an industrial controller / endpoint.
/// Captures complete resource telemetry, hardware component states, active processes, and event logs.
/// Includes a SHA-256 cryptographic digest for tamper-detection.
/// </summary>
[Table("diagnostic_snapshots")]
public class DiagnosticSnapshot
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [Column("client_pc_id")]
    public Guid ClientPcId { get; set; }

    public ClientPc? ClientPc { get; set; }

    [Required]
    [MaxLength(255)]
    [Column("hostname")]
    public string Hostname { get; set; } = string.Empty;

    [MaxLength(255)]
    [Column("machine_identifier")]
    public string? MachineIdentifier { get; set; }

    [Required]
    [MaxLength(128)]
    [Column("captured_by_user_id")]
    public string CapturedByUserId { get; set; } = "system";

    [MaxLength(255)]
    [Column("captured_by_user_name")]
    public string? CapturedByUserName { get; set; }

    [Column("captured_at_utc")]
    public DateTimeOffset CapturedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Raw JSON payload capturing complete diagnostic state.</summary>
    [Required]
    [Column("snapshot_payload_json")]
    public string SnapshotPayloadJson { get; set; } = string.Empty;

    /// <summary>SHA-256 cryptographic digest of SnapshotPayloadJson ensuring tamper detection.</summary>
    [Required]
    [MaxLength(64)]
    [Column("payload_hash_sha256")]
    public string PayloadHashSha256 { get; set; } = string.Empty;

    [MaxLength(128)]
    [Column("organization_id")]
    public string? OrganizationId { get; set; }
}
