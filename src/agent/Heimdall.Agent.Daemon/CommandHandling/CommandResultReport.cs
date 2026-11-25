namespace Heimdall.Agent.Daemon.CommandHandling;

using System;
using System.Text.Json.Nodes;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Sanitization;
using Heimdall.Shared.Protos;
using Google.Protobuf.WellKnownTypes;

/// <summary>
/// The outcome of one server command, published on the agent's events channel (contract
/// "heimdall.command-result/1", source <see cref="Source"/>), so the backend can show whether a delivered
/// command was executed, failed or rejected, and why. Before, results only reached the agent's local log: a
/// command rejected because the agent's clock was off showed as "Delivered" for ever.
/// The payload names the command by type and nonce; it never carries the command's payload.
/// </summary>
public static class CommandResultReport
{
    public const string Source = "AgentCommand";
    public const string Schema = "heimdall.command-result/1";
    public const int MaxMessageLength = 1000;

    public static AgentEventMessage Build(string machineIdentifier, string hostname, ServerCommand command, CommandExecutionResult result, DateTimeOffset at)
    {
        bool rejected = result.ErrorCode == ErrorCode.SignatureVerificationFailed;
        string message = Shorten(result.Message ?? string.Empty);
        string outcome = result.Success ? "executed" : rejected ? "rejected" : "failed";
        string hint = rejected && IsClockRelated(message)
            ? " Check this PC's clock: signed commands carry the backend's time and allow 5 minutes of difference (synchronise it with NTP)."
            : string.Empty;

        var payload = new JsonObject
        {
            ["schema"] = Schema,
            ["type"] = command.Type,
            ["nonce"] = string.IsNullOrEmpty(command.Nonce) ? null : command.Nonce,
            ["outcome"] = outcome,
            ["success"] = result.Success,
            ["errorCode"] = result.ErrorCode.ToString(),
            ["message"] = message,
            ["agentTimeUtc"] = at.UtcDateTime
        };

        return new AgentEventMessage
        {
            MachineIdentifier = machineIdentifier,
            Hostname = hostname,
            EventId = string.IsNullOrEmpty(command.Nonce) ? $"command:{Guid.NewGuid():N}" : $"command:{command.Nonce}",
            Source = Source,
            Level = result.Success ? "Info" : "Warning",
            Message = Shorten($"{command.Type} {outcome}: {message}{hint}"),
            Timestamp = Timestamp.FromDateTimeOffset(at),
            PayloadJson = payload.ToJsonString()
        };
    }

    /// <summary>True for the rejections a wrong clock causes ("issued in the future", "expired at").</summary>
    public static bool IsClockRelated(string message) =>
        message.Contains("issued in the future", StringComparison.OrdinalIgnoreCase)
        || message.Contains("expired at", StringComparison.OrdinalIgnoreCase);

    private static string Shorten(string text) => StringSanitizer.Truncate(text, MaxMessageLength);
}
