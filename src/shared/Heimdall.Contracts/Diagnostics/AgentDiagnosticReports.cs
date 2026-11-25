namespace Heimdall.Contracts.Diagnostics;

using System;

/// <summary>
/// Post-mortem crash report of the edge agent: written to its crash directory by the supervisor when the agent
/// stops abnormally, sent after the restart to <c>POST api/v1/DiagnosticSnapshot/crash-telemetry</c>.
/// </summary>
public class CrashTelemetryReportDto
{
    public string Hostname { get; set; } = string.Empty;
    public string MachineIdentifier { get; set; } = string.Empty;
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public int ExitCode { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string? ExceptionType { get; set; }
    public string? StackTrace { get; set; }
    public long WorkingSetBytes { get; set; }
    public int ThreadCount { get; set; }
    public string? EnvironmentInfo { get; set; }
}

/// <summary>
/// A recipe file the agent's watcher saw change, delivered in order through the agent's outbox to
/// <c>POST api/v1/DiagnosticSnapshot/recipe-changed</c>.
/// </summary>
public class RecipeChangedEventDto
{
    public string MachineIdentifier { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string ChecksumSha256 { get; set; } = string.Empty;
    public string? PreviousChecksumSha256 { get; set; }
    public string ChangeType { get; set; } = "Modified";
    public DateTimeOffset TimestampUtc { get; set; } = DateTimeOffset.UtcNow;
    public string Actor { get; set; } = "SystemWatcher";
    public long FileSizeBytes { get; set; }
}
