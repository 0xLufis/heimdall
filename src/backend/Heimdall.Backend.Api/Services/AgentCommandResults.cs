namespace Heimdall.Backend.Api.Services;

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// The outcome an agent reports for a command it was sent (agent event source <see cref="Source"/>, contract
/// "heimdall.command-result/1": <c>nonce</c>, <c>success</c>, <c>message</c>). It is stored as an agent event like any
/// other, and completes the queued command it names by nonce: <see cref="QueuedAgentCommand.Result"/> becomes
/// "completed: …" or "failed: …", so the command list shows <c>completed</c> or <c>failed</c> with the agent's reason
/// instead of "delivered" for ever. Only the reporting device's own commands are matched, and only the first outcome
/// counts (a replayed copy the agent rejects as a replay does not overwrite it).
/// </summary>
public static class AgentCommandResults
{
    public const string Source = "AgentCommand";

    public static async Task<bool> ApplyAsync(AppDbContext db, Guid clientPcId, string? payloadJson, DateTimeOffset now, ILogger logger,
        CancellationToken cancellationToken)
    {
        if (!TryRead(payloadJson, out var nonce, out var success, out var message)) return false;

        var command = await db.QueuedAgentCommands.FirstOrDefaultAsync(c => c.ClientPcId == clientPcId && c.Nonce == nonce, cancellationToken);
        if (command == null || QueuedAgentCommand.IsAgentOutcome(command.Result)) return false;

        command.IsProcessed = true;
        command.DeliveredAt ??= now;
        command.Result = QueuedAgentCommand.AgentOutcome(success, message);
        if (!success)
        {
            logger.LogWarning("Agent reported command {Type} ({CommandId}) as not executed: {Message}", command.Type, command.Id, message);
        }
        return true;
    }

    private static bool TryRead(string? payloadJson, out string nonce, out bool success, out string message)
    {
        nonce = string.Empty;
        success = false;
        message = string.Empty;
        if (string.IsNullOrWhiteSpace(payloadJson)) return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("nonce", out var n) || n.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("success", out var s) || s.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }
            nonce = n.GetString()!.Trim();
            success = s.GetBoolean();
            message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()!.Trim() : string.Empty;
            return nonce.Length is > 0 and <= 64;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
