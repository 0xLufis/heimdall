using System.Text;
using App.Agent.Daemon;
using App.Agent.Daemon.CommandHandling;
using App.Backend.Api.Services;
using App.Contracts.Security;
using App.Infrastructure.Security;
using App.Shared.Entities;
using App.Shared.Protos;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Envelope signatures bind a command's type, target machine, payload, validity window and nonce:
/// a captured command cannot be replayed, redirected, re-typed or used after it expired.
/// </summary>
public class CommandEnvelopeTests : IDisposable
{
    private static readonly CommandSigner Signer = new(privateKeyPem: null, allowTemporaryKey: true);
    private const string Machine = "HMD-ENVELOPE-1";
    private readonly string _stateDirectory = Path.Combine(Path.GetTempPath(), "heimdall-envelope-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_stateDirectory)) Directory.Delete(_stateDirectory, recursive: true);
    }

    private static ServerCommand Issue(string type = "FILE_CHECK", string payload = "C:\\Recipes\\a.csv", DateTimeOffset? at = null, TimeSpan? lifetime = null)
    {
        var command = Signer.Sign(new QueuedAgentCommand { Type = type, Payload = payload, CreatedAt = at ?? DateTimeOffset.UtcNow }, Machine, lifetime);
        return TelemetryIngestionService.ToServerCommand(command);
    }

    private static CommandAuthenticator Agent(AgentConfig? config = null, ICommandReplayGuard? guard = null, TimeProvider? clock = null) =>
        new(new ConfigurationService(NullLogger<ConfigurationService>.Instance,
                config ?? new AgentConfig { ServerPublicKey = Signer.PublicKeyPem }),
            new CommandSigningTests.FixedIdentity(Machine), guard ?? new CommandReplayGuard(), clock);

    [Theory]
    [InlineData(long.MaxValue, 0L)]
    [InlineData(long.MinValue, 0L)]
    [InlineData(0L, long.MaxValue)]
    [InlineData(0L, -62135596800001L)] // one millisecond before 0001-01-01
    public void OutOfRangeTimes_AreRejected_NotThrown(long issuedAtUnixMs, long expiresAtUnixMs)
    {
        var command = Issue();
        if (issuedAtUnixMs != 0) command.IssuedAtUnixMs = issuedAtUnixMs;
        if (expiresAtUnixMs != 0) command.ExpiresAtUnixMs = expiresAtUnixMs;

        var result = Agent().Authenticate(command); // used to throw ArgumentOutOfRangeException before the signature check
        Assert.False(result.Accepted);
        Assert.Contains("out of range", result.Reason);
    }

    [Fact]
    public void ValidCommand_IsAcceptedOnce_ThenRejectedAsReplay()
    {
        var agent = Agent();
        var command = Issue();
        Assert.True(agent.Authenticate(command).Accepted);
        var replay = agent.Authenticate(command);
        Assert.False(replay.Accepted);
        Assert.Contains("replay", replay.Reason);
    }

    [Fact]
    public void ChangingTheType_PayloadOrTimes_BreaksTheSignature()
    {
        var original = Issue(type: "SET_MASTER_POLICY", payload: "{\"AllowRemoteExecution\":true}");

        var retyped = original.Clone();
        retyped.Type = "UPDATE_CONFIG";
        Assert.False(Agent().Authenticate(retyped).Accepted);

        var altered = original.Clone();
        altered.Payload = "{\"AllowRemoteExecution\":false}";
        Assert.False(Agent().Authenticate(altered).Accepted);

        var extended = original.Clone();
        extended.ExpiresAtUnixMs += 60_000;
        Assert.False(Agent().Authenticate(extended).Accepted);

        var renonced = original.Clone();
        renonced.Nonce = new string('0', 32);
        Assert.False(Agent().Authenticate(renonced).Accepted);

        // Type case is normalized on both sides.
        var lowerCase = original.Clone();
        lowerCase.Type = "set_master_policy";
        Assert.True(Agent().Authenticate(lowerCase).Accepted);
    }

    [Fact]
    public void CommandForAnotherMachine_IsRejected_EvenIfTheTargetFieldIsRewritten()
    {
        var command = Signer.Sign(new QueuedAgentCommand { Type = "FILE_CHECK", Payload = "x", CreatedAt = DateTimeOffset.UtcNow }, "OTHER-MACHINE");
        var wire = TelemetryIngestionService.ToServerCommand(command);
        Assert.False(Agent().Authenticate(wire).Accepted);
        wire.TargetMachineIdentifier = Machine;
        Assert.False(Agent().Authenticate(wire).Accepted);
    }

    [Fact]
    public void ExpiredAndFutureCommands_AreRejected_WithinClockSkewTolerance()
    {
        var issued = DateTimeOffset.Parse("2026-11-13T00:00:00Z");
        var command = Issue(at: issued, lifetime: TimeSpan.FromHours(1));

        Assert.False(Agent(clock: new ManualClock(issued.AddHours(1) + CommandEnvelope.MaxClockSkew + TimeSpan.FromSeconds(1))).Authenticate(command).Accepted);
        Assert.True(Agent(clock: new ManualClock(issued.AddHours(1) + CommandEnvelope.MaxClockSkew - TimeSpan.FromSeconds(1))).Authenticate(command).Accepted);
        Assert.False(Agent(clock: new ManualClock(issued - CommandEnvelope.MaxClockSkew - TimeSpan.FromSeconds(1))).Authenticate(command).Accepted);
    }

    [Fact]
    public void Signer_RefusesOverlongLifetimes_AndMissingTargets()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Issue(lifetime: CommandEnvelope.MaxLifetime + TimeSpan.FromMinutes(1)));
        Assert.Throws<ArgumentException>(() => Signer.Sign(new QueuedAgentCommand { Type = "FILE_CHECK", Payload = "x" }, " "));
    }

    [Fact]
    public void LegacyPayloadOnlySignature_IsRejectedUnlessAllowed()
    {
        var legacy = new ServerCommand { Type = "FILE_CHECK", Payload = "x", Signature = Signer.SignPayload("x") };
        Assert.False(Agent().Authenticate(legacy).Accepted);
        Assert.True(Agent(new AgentConfig { ServerPublicKey = Signer.PublicKeyPem, AllowLegacyCommandSignatures = true }).Authenticate(legacy).Accepted);
        legacy.Signature = Signer.SignPayload("y");
        Assert.False(Agent(new AgentConfig { ServerPublicKey = Signer.PublicKeyPem, AllowLegacyCommandSignatures = true }).Authenticate(legacy).Accepted);
    }

    [Fact]
    public void LegacySignatures_CanBeSwitchedOffOnTheBackend()
    {
        Assert.True(CommandSigner.ParseLegacySignatures(null));
        Assert.False(CommandSigner.ParseLegacySignatures("false"));
        using var envelopeOnly = new CommandSigner(privateKeyPem: null, allowTemporaryKey: true, emitLegacySignatures: false);
        var command = envelopeOnly.Sign(new QueuedAgentCommand { Type = "FILE_CHECK", Payload = "x", CreatedAt = DateTimeOffset.UtcNow }, Machine);
        Assert.Null(command.Signature);
        Assert.NotNull(command.EnvelopeSignature);
    }

    [Fact]
    public void ReplayGuard_SurvivesARestart_AndForgetsExpiredNonces()
    {
        var path = Path.Combine(_stateDirectory, "command-nonces.json");
        Directory.CreateDirectory(_stateDirectory);
        var now = DateTimeOffset.Parse("2026-11-13T00:00:00Z");
        Assert.True(new CommandReplayGuard(path).TryRegister("n1", now.AddHours(1), now));

        var restarted = new CommandReplayGuard(path);
        Assert.False(restarted.TryRegister("n1", now.AddHours(1), now.AddMinutes(1)));
        // Once n1's command expired (plus skew) the entry is pruned.
        Assert.True(restarted.TryRegister("n2", now.AddDays(1), now.AddHours(2)));
        Assert.Equal(1, restarted.Count);

        var command = Issue();
        var agentWithLedger = Agent(guard: new CommandReplayGuard(path));
        Assert.True(agentWithLedger.Authenticate(command).Accepted);
        Assert.False(Agent(guard: new CommandReplayGuard(path)).Authenticate(command).Accepted);
    }

    [Fact]
    public void Canonicalize_RejectsMultiLineFields()
    {
        Assert.Throws<ArgumentException>(() => CommandEnvelope.Canonicalize("FILE_CHECK\nX", Machine, "p", 1, 2, "n"));
        Assert.Throws<ArgumentException>(() => CommandEnvelope.Canonicalize("FILE_CHECK", Machine, "p", 1, 2, "n\r"));
        var bytes = CommandEnvelope.Canonicalize("file_check", Machine, "line1\nline2", 1, 2, "n");
        Assert.EndsWith("\nn\nline1\nline2", Encoding.UTF8.GetString(bytes));
        Assert.StartsWith(CommandEnvelope.Header + "\nFILE_CHECK\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    public async Task CommandHandler_ExecutesAnEnvelopeCommandOnce_AndAppliesConfigWithoutReverifying()
    {
        var configService = new ConfigurationService(NullLogger<ConfigurationService>.Instance,
            new AgentConfig { ServerPublicKey = Signer.PublicKeyPem, HeartbeatIntervalSeconds = 10 });
        var authenticator = new CommandAuthenticator(configService, new CommandSigningTests.FixedIdentity(Machine));
        var handler = new CommandHandler(configService, new App.Agent.Daemon.Infrastructure.FileSystem.FileSystemScanner(),
            NullLogger<CommandHandler>.Instance, authenticator: authenticator);

        var command = Issue(type: "UPDATE_CONFIG", payload: "{\"HeartbeatIntervalSeconds\":30}");
        var first = await handler.HandleCommandAsync(command);
        Assert.True(first.Success, first.Message);
        Assert.Equal(30, configService.Config.HeartbeatIntervalSeconds);

        var replay = await handler.HandleCommandAsync(command);
        Assert.False(replay.Success);
        Assert.Equal(App.Contracts.Errors.ErrorCode.SignatureVerificationFailed, replay.ErrorCode);
    }
}
