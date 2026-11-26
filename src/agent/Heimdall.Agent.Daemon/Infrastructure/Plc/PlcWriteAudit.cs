namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Linq;
using System.Text.Json.Nodes;
using Heimdall.Agent.Daemon.Lifecycle;
using Heimdall.Contracts.Sanitization;
using Heimdall.Shared.Protos;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging;

/// <summary>
/// One attempted PLC write of a Lua plugin (<c>plc.write</c> or <c>plc.command</c>), accepted or not.
/// </summary>
/// <param name="PluginId">The plugin that asked.</param>
/// <param name="Function"><c>plc.write</c> or <c>plc.command</c>.</param>
/// <param name="Driver">The driver named in the call (as given, when it does not exist).</param>
/// <param name="Symbol">The member path inside <c>stCommand</c> (<c>plc.write</c>), or <c>stCommand</c> (<c>plc.command</c>).</param>
/// <param name="Value">The value(s) as text (<c>7</c>, <c>true</c>, <c>command 7, params [1.5, 0]</c>).</param>
/// <param name="Outcome"><see cref="PlcWriteResult.Outcome"/>: accepted, refused or failed.</param>
/// <param name="Reason">Why it was refused or failed.</param>
/// <param name="Timestamp">When the agent decided (UTC).</param>
/// <param name="Target">The PLC instance path written or refused, when known.</param>
/// <param name="RequestId">The request id of a command, when one was chosen.</param>
/// <param name="SuppressedRefusals">Rate-limited refusals of this plugin since its previous audit record that got no record of their own.</param>
public sealed record PlcWriteAuditRecord(
    string PluginId, string Function, string Driver, string Symbol, string Value, string Outcome, string? Reason,
    DateTimeOffset Timestamp, string? Target = null, uint? RequestId = null, long SuppressedRefusals = 0);

/// <summary>Where every attempted PLC write is recorded.</summary>
public interface IPlcWriteAudit
{
    /// <summary>
    /// Whether a record can be stored durably right now (the agent knows its machine identity and the durable outbox has
    /// room for it). A write is refused when not, before anything is sent.
    /// </summary>
    bool CanRecord(out string? reason);

    /// <summary>
    /// Records the attempt in the agent log and durably for the backend. False when the durable record could not be
    /// stored (it is still in the agent log). Never throws.
    /// </summary>
    bool Record(PlcWriteAuditRecord record);
}

/// <summary>
/// The audit event of a PLC write (contract "heimdall.plc-write/1", source <see cref="Source"/>), published on the
/// agent's events channel like the command results. The backend keeps the event's <c>Message</c> (and source, level,
/// time, event id) in <c>agent_events</c>; that message therefore carries every field: plugin, driver, symbol, value,
/// outcome, reason. The JSON payload repeats them in structured form for consumers that read it.
/// </summary>
public static class PlcWriteAuditReport
{
    public const string Source = "AgentPlcWrite";
    public const string Schema = "heimdall.plc-write/1";
    public const int MaxMessageLength = 1000;
    public const int MaxFieldLength = 200;

    public static AgentEventMessage Build(string machineIdentifier, string hostname, PlcWriteAuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        string plugin = Clean(record.PluginId), driver = Clean(record.Driver), symbol = Clean(record.Symbol), value = Clean(record.Value);
        string? reason = record.Reason == null ? null : Clean(record.Reason, 600);
        string? target = record.Target == null ? null : Clean(record.Target);

        var payload = new JsonObject
        {
            ["schema"] = Schema,
            ["plugin"] = plugin,
            ["function"] = record.Function,
            ["driver"] = driver,
            ["symbol"] = symbol,
            ["value"] = value,
            ["outcome"] = record.Outcome,
            ["reason"] = reason,
            ["target"] = target,
            ["requestId"] = record.RequestId,
            ["suppressedRefusals"] = record.SuppressedRefusals,
            ["agentTimeUtc"] = record.Timestamp.UtcDateTime
        };

        string text = $"{record.Function} {record.Outcome}: plugin '{plugin}' {driver}/{symbol} = {value}"
                      + (target != null ? $" ({target})" : string.Empty)
                      + (record.RequestId is { } id ? $" request {id}" : string.Empty)
                      + (reason != null ? $": {reason}" : string.Empty)
                      + (record.SuppressedRefusals > 0 ? $" [{record.SuppressedRefusals} rate-limited refusals before this one were not recorded one by one]" : string.Empty);

        return new AgentEventMessage
        {
            MachineIdentifier = machineIdentifier,
            Hostname = hostname,
            EventId = $"plc-write:{Guid.NewGuid():N}",
            Source = Source,
            Level = record.Outcome == PlcWriteResult.OutcomeAccepted ? "Info" : "Warning",
            Message = StringSanitizer.Truncate(text, MaxMessageLength),
            Timestamp = Timestamp.FromDateTimeOffset(record.Timestamp),
            PayloadJson = payload.ToJsonString()
        };
    }

    /// <summary>Control characters replaced, cut to <paramref name="max"/> characters (the values come from a plugin).</summary>
    public static string Clean(string? text, int max = MaxFieldLength) =>
        StringSanitizer.Truncate(new string((text ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c).ToArray()), max);
}

/// <summary>
/// <see cref="IPlcWriteAudit"/> on the agent log and the durable audit outbox (<see cref="IAgentAuditOutbox"/>, delivered
/// on the MQTT events topic into the backend's <c>agent_events</c>).
/// </summary>
public sealed class PlcWriteAuditor : IPlcWriteAudit
{
    private readonly IAgentAuditOutbox _outbox;
    private readonly Func<string?> _machineIdentifier;
    private readonly ILogger _logger;
    private readonly string _hostname;

    public PlcWriteAuditor(IAgentAuditOutbox outbox, Func<string?> machineIdentifier, ILogger logger)
    {
        _outbox = outbox ?? throw new ArgumentNullException(nameof(outbox));
        _machineIdentifier = machineIdentifier ?? throw new ArgumentNullException(nameof(machineIdentifier));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _hostname = StringSanitizer.ToSafeToken(Environment.MachineName, "endpoint");
    }

    public bool CanRecord(out string? reason)
    {
        reason = null;
        bool known = false;
        try
        {
            known = !string.IsNullOrWhiteSpace(_machineIdentifier());
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException)
        {
            // not known yet
        }
        if (!known)
        {
            reason = "the agent has no machine identity yet, so the write could not be audited";
            return false;
        }
        // Fail closed when the record could not be stored (security review r8 F9: with the broker blocked, harmless writes
        // filled the outbox, and every later write was made with its record in the agent log only).
        return _outbox.HasRoomForAudit(out reason);
    }

    public bool Record(PlcWriteAuditRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        try
        {
            _logger.Log(record.Outcome == PlcWriteResult.OutcomeAccepted ? LogLevel.Information : LogLevel.Warning,
                "PLC write audit: {Function} {Outcome} for plugin {PluginId}: {Driver}/{Symbol} = {Value} ({Target}) request {RequestId}: {Reason}",
                record.Function, record.Outcome, PlcWriteAuditReport.Clean(record.PluginId), PlcWriteAuditReport.Clean(record.Driver),
                PlcWriteAuditReport.Clean(record.Symbol), PlcWriteAuditReport.Clean(record.Value), record.Target, record.RequestId, record.Reason);

            string? machineIdentifier = _machineIdentifier();
            if (string.IsNullOrWhiteSpace(machineIdentifier))
            {
                _logger.LogError("PLC write audit: the agent has no machine identity yet; the audit record above stays in the agent log only.");
                return false;
            }
            // Refusals may not push accepted or failed writes out of the bounded outbox (a plugin could flood refusals).
            bool priority = record.Outcome != PlcWriteResult.OutcomeRefused;
            return _outbox.EnqueueAudit(PlcWriteAuditReport.Build(machineIdentifier, _hostname, record), priority);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "PLC write audit: recording {Function} of plugin {PluginId} failed", record.Function, record.PluginId);
            return false;
        }
    }
}
