using System.Text.Json.Nodes;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.CommandHandling;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Errors;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// An agent whose clock is off rejects every signed command. The agent now reports each command's outcome on its
/// events channel and the backend completes the queued command with it; the backend also measures each agent's
/// clock offset from its live reports and flags it beyond the command tolerance.
/// </summary>
public class CommandOutcomeAndClockSkewTests
{
    private static readonly CommandSigner Signer = new(privateKeyPem: null, allowTemporaryKey: true);

    private static TelemetryIngestionService Ingestion(TestDbContextFactory factory, Heimdall.Shared.Data.AppDbContext db) =>
        new(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
            new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" },
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());

    [Fact]
    public async Task AgentWhoseClockIsBehind_RejectsTheCommand_AndReportsWhy()
    {
        const string machine = "HMD-OUTCOME-1";
        var issuedAt = DateTimeOffset.UtcNow;
        var command = TelemetryIngestionService.ToServerCommand(
            Signer.Sign(new QueuedAgentCommand { Type = "UPDATE_CONFIG", Payload = "{\"HeartbeatIntervalSeconds\":30}", CreatedAt = issuedAt }, machine));

        // The plant PC's clock is ten minutes slow.
        var agentClock = new ManualClock(issuedAt - TimeSpan.FromMinutes(10));
        var handler = new CommandHandler(
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig { ServerPublicKey = Signer.PublicKeyPem }),
            NullLogger<CommandHandler>.Instance,
            authenticator: CommandSigningTests.AgentAuthenticator(Signer, machine, new AgentConfig { ServerPublicKey = Signer.PublicKeyPem }, agentClock));
        var result = await handler.HandleCommandAsync(command);
        Assert.False(result.Success);

        var report = CommandResultReport.Build(machine, "ipc-1", command, result, agentClock.GetUtcNow());
        Assert.Equal(CommandResultReport.Source, report.Source);
        Assert.Equal("Warning", report.Level);
        Assert.Equal($"command:{command.Nonce}", report.EventId);
        Assert.Contains("UPDATE_CONFIG rejected", report.Message);
        Assert.Contains("issued in the future", report.Message);
        Assert.Contains("NTP", report.Message);
        var payload = JsonNode.Parse(report.PayloadJson)!.AsObject();
        Assert.Equal("rejected", payload["outcome"]!.GetValue<string>());
        Assert.Equal(command.Nonce, payload["nonce"]!.GetValue<string>());
        Assert.DoesNotContain("HeartbeatIntervalSeconds", report.PayloadJson); // never the command's payload

        var executed = CommandResultReport.Build(machine, "ipc-1", command, new CommandExecutionResult(true, "Configuration updated successfully"), issuedAt);
        Assert.Equal("Info", executed.Level);
        Assert.Equal("UPDATE_CONFIG executed: Configuration updated successfully", executed.Message);
    }

    /// <summary>What Npgsql does with a text parameter: strict UTF-8, which throws on half a surrogate pair.</summary>
    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    [Fact]
    public async Task AnOutcomeCutInsideASurrogatePair_KeepsNoHalfOfIt()
    {
        // Follow-up command-outcome-truncation: Result holds 255 characters. "failed: " (8) + 246 + an emoji (2) is 256, so
        // text[..255] kept a lone high surrogate, Npgsql refused the parameter, and the save of the command row and of the
        // agent event stored with it failed: the outcome was lost.
        const string grin = "\U0001F600";
        string cut = QueuedAgentCommand.AgentOutcome(success: false, new string('x', 246) + grin);
        Assert.Equal(QueuedAgentCommand.FailedResultPrefix + new string('x', 246), cut);
        StrictUtf8.GetBytes(cut);
        // A pair that ends at the limit stays whole.
        string whole = QueuedAgentCommand.AgentOutcome(success: false, new string('x', 245) + grin);
        Assert.Equal(255, whole.Length);
        Assert.EndsWith(grin, whole);

        // The agent cuts its message the same way: no replacement character for a split pair at its end.
        var longReport = CommandResultReport.Build("HMD-OUTCOME-3", "ipc-grin", new ServerCommand { Type = "UPDATE_CONFIG", Nonce = "nonce-long" },
            new CommandExecutionResult(false, new string('x', CommandResultReport.MaxMessageLength - 1) + grin, ErrorCode.InvalidPayload), DateTimeOffset.UtcNow);
        Assert.Equal(new string('x', CommandResultReport.MaxMessageLength - 1), JsonNode.Parse(longReport.PayloadJson)!["message"]!.GetValue<string>());

        // Through the ingestion: the stored result is the safe cut.
        var factory = TestSupport.NewFactory("command-outcome-surrogate");
        var pcId = Guid.NewGuid();
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = pcId, Hostname = "ipc-grin", MacAddress = "02:00:00:00:07:03", MachineIdentifier = "HMD-OUTCOME-3" });
            seed.QueuedAgentCommands.Add(new QueuedAgentCommand
            {
                Id = Guid.NewGuid(),
                ClientPcId = pcId,
                Type = "UPDATE_CONFIG",
                Payload = "{}",
                Nonce = "nonce-grin",
                IsProcessed = true,
                DeliveredAt = DateTimeOffset.UtcNow,
                ExpiresAt = DateTimeOffset.UtcNow.AddDays(1),
                CreatedAt = DateTimeOffset.UtcNow
            });
            await seed.SaveChangesAsync();
        }
        await using (var db = factory.CreateDbContext())
        {
            var report = CommandResultReport.Build("HMD-OUTCOME-3", "ipc-grin", new ServerCommand { Type = "UPDATE_CONFIG", Nonce = "nonce-grin" },
                new CommandExecutionResult(false, new string('x', 246) + grin, ErrorCode.InvalidPayload), DateTimeOffset.UtcNow);
            Assert.True(await Ingestion(factory, db).ProcessAgentEventAsync(report));
        }
        await using var check = factory.CreateDbContext();
        var stored = (await check.QueuedAgentCommands.AsNoTracking().SingleAsync(c => c.Nonce == "nonce-grin")).Result!;
        Assert.Equal(cut, stored);
        StrictUtf8.GetBytes(stored);
    }

    [Fact]
    public async Task ReportedOutcomes_CompleteTheQueuedCommands_FirstOutcomeWins()
    {
        var factory = TestSupport.NewFactory("command-outcome");
        var pcId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(new ClientPc { Id = pcId, Hostname = "ipc-outcome", MacAddress = "02:00:00:00:07:02", MachineIdentifier = "HMD-OUTCOME-2" });
            foreach (var nonce in new[] { "nonce-ok", "nonce-clock", "nonce-silent" })
            {
                seed.QueuedAgentCommands.Add(new QueuedAgentCommand
                {
                    Id = Guid.NewGuid(),
                    ClientPcId = pcId,
                    Type = "UPDATE_CONFIG",
                    Payload = "{}",
                    Nonce = nonce,
                    IsProcessed = true,
                    DeliveredAt = now,
                    ExpiresAt = now.AddDays(1),
                    CreatedAt = now
                });
            }
            await seed.SaveChangesAsync();
        }

        async Task Report(string nonce, CommandExecutionResult result)
        {
            await using var db = factory.CreateDbContext();
            var message = CommandResultReport.Build("HMD-OUTCOME-2", "ipc-outcome", new ServerCommand { Type = "UPDATE_CONFIG", Nonce = nonce }, result, now);
            Assert.True(await Ingestion(factory, db).ProcessAgentEventAsync(message));
        }

        await Report("nonce-ok", new CommandExecutionResult(true, "Configuration updated successfully"));
        await Report("nonce-clock", new CommandExecutionResult(false,
            "Signature verification failed: the command was issued in the future (clock skew beyond tolerance)", ErrorCode.SignatureVerificationFailed));
        // A copy of the executed command arriving again is rejected as a replay: it does not overwrite the outcome.
        await Report("nonce-ok", new CommandExecutionResult(false, "Signature verification failed: the command's nonce was already used (replay)",
            ErrorCode.SignatureVerificationFailed));

        await using var check = factory.CreateDbContext();
        var items = (await check.QueuedAgentCommands.AsNoTracking().ToListAsync())
            .ToDictionary(c => c.Nonce!, c => AgentCommandSummaries.ToListItem(c, now));
        Assert.Equal(AgentCommandSummaries.Completed, items["nonce-ok"].Status);
        Assert.Equal("Configuration updated successfully", items["nonce-ok"].Result);
        Assert.Equal(AgentCommandSummaries.Failed, items["nonce-clock"].Status);
        Assert.Contains("issued in the future", items["nonce-clock"].Result);
        Assert.NotNull(items["nonce-clock"].DeliveredAt);
        Assert.Equal(AgentCommandSummaries.Delivered, items["nonce-silent"].Status); // an older agent reports nothing
        Assert.Equal(3, await check.AgentEvents.CountAsync(e => e.Source == CommandResultReport.Source && e.ClientPcId == pcId));

        // The list filters follow the outcomes.
        var controller = new AgentCommandController(factory, NullLogger<AgentCommandController>.Instance, Signer);
        async Task<string[]> Listed(string status) =>
            Assert.IsType<Heimdall.Backend.Api.Dtos.AgentCommandListDto>(Assert.IsType<OkObjectResult>(await controller.List(pcId, status)).Value)
                .Items.Select(i => i.Status).ToArray();
        Assert.Equal(new[] { AgentCommandSummaries.Completed }, await Listed("completed"));
        Assert.Equal(new[] { AgentCommandSummaries.Failed }, await Listed("failed"));
        Assert.Equal(new[] { AgentCommandSummaries.Delivered }, await Listed("delivered"));
    }

    [Fact]
    public async Task AgentClockBeyondTheTolerance_IsFlaggedOnce_ListedWithTheOffset_AndClearedWhenSynchronised()
    {
        var factory = TestSupport.NewFactory("clock-skew");
        string machine = "HMD-SKEW-" + Guid.NewGuid().ToString("N")[..8];
        var arrival = DateTimeOffset.UtcNow;

        async Task Report(TimeSpan agentClockOffset, DateTimeOffset receivedAt)
        {
            await using var db = factory.CreateDbContext();
            var response = await Ingestion(factory, db).ProcessSystemInfoAsync(new SystemInfoRequest
            {
                Hostname = "ipc-skew",
                MachineIdentifier = machine,
                MacAddress = "02:00:00:00:07:01",
                LastOnline = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(receivedAt + agentClockOffset),
                Replayed = false
            }, receivedAt: receivedAt);
            Assert.True(response.Success, response.Message);
        }

        async Task<List<AgentEvent>> ClockEvents()
        {
            await using var db = factory.CreateDbContext();
            return await db.AgentEvents.AsNoTracking().Where(e => e.Source == "AgentClock").OrderBy(e => e.Timestamp).ToListAsync();
        }

        // Ten minutes behind: every command is rejected as issued in the future. Flagged once, not per report.
        await Report(TimeSpan.FromMinutes(-10), arrival);
        await Report(TimeSpan.FromMinutes(-10), arrival.AddSeconds(10));
        var flagged = Assert.Single(await ClockEvents());
        Assert.Equal("Warning", flagged.Level);
        Assert.Contains("10 min 0 s behind", flagged.Message);
        Assert.Contains("NTP", flagged.Message);
        Assert.Equal(600, AgentClock.OffsetSeconds(machine));

        // The client PC list carries the offset (null for a PC this backend has no live report of).
        await using (var db = factory.CreateDbContext())
        {
            var controller = new ClientPcController(new ControllerRepository(db), NullLogger<ClientPcController>.Instance);
            var listed = Assert.IsAssignableFrom<IEnumerable<Heimdall.Backend.Api.Dtos.ClientPcDto>>(Assert.IsType<OkObjectResult>((await controller.GetClientPcs()).Result).Value);
            Assert.Equal(600, Assert.Single(listed, pc => pc.MachineIdentifier == machine).AgentClockOffsetSeconds);
        }

        // NTP corrected the clock: one event says so.
        await Report(TimeSpan.Zero, arrival.AddSeconds(20));
        var events = await ClockEvents();
        Assert.Equal(2, events.Count);
        Assert.Equal("Info", events[1].Level);
        Assert.Contains("back within", events[1].Message);
        Assert.Equal(0, AgentClock.OffsetSeconds(machine));
        Assert.Null(AgentClock.OffsetSeconds("HMD-NEVER-REPORTED"));
    }
}
