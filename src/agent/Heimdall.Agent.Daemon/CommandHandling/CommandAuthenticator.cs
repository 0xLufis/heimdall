namespace Heimdall.Agent.Daemon.CommandHandling;

using System;
using System.Text;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Protos;
using Microsoft.Extensions.Logging;

/// <summary>Outcome of <see cref="ICommandAuthenticator.Authenticate"/>.</summary>
/// <param name="Accepted">True when the command may execute.</param>
/// <param name="Reason">Why it was accepted or rejected (logged; never contains the payload).</param>
public sealed record CommandAuthentication(bool Accepted, string Reason)
{
    public static CommandAuthentication Accept(string reason) => new(true, reason);
    public static CommandAuthentication Reject(string reason) => new(false, reason);
}

/// <summary>Decides whether a server command is authentic and may execute exactly now, here, once.</summary>
public interface ICommandAuthenticator
{
    CommandAuthentication Authenticate(ServerCommand command);
}

/// <summary>
/// Authenticates server commands.
/// <list type="bullet">
/// <item><b>Envelope signature</b> (version 2, <see cref="ServerCommand.EnvelopeSignature"/>): the RSA
/// signature must cover <see cref="CommandEnvelope.Canonicalize"/> of the command type, this agent's own
/// machine identifier, the payload, issue time, expiry and nonce. The command must be addressed to this
/// machine, issued no later than now plus <see cref="CommandEnvelope.MaxClockSkew"/>, not expired (same
/// tolerance), live at most <see cref="CommandEnvelope.MaxLifetime"/>, and its nonce must be unused
/// (<see cref="ICommandReplayGuard"/>).</item>
/// <item><b>Legacy payload-only signature</b> (<see cref="ServerCommand.Signature"/> without an envelope):
/// rejected unless <c>AllowLegacyCommandSignatures</c> is set (compatibility window with backends that
/// predate the envelope).</item>
/// <item>Without <c>ServerPublicKey</c> and with the development switch <c>AllowUnsignedCommands</c>,
/// signatures are not checked: development builds only, and not in the Production environment
/// (<c>UnsignedCommandsDevBypass</c>; logged by the configuration service). Release builds reject every
/// command without a server key.</item>
/// </list>
/// </summary>
public sealed class CommandAuthenticator : ICommandAuthenticator
{
    private readonly IConfigurationService _configService;
    private readonly IMachineIdentity? _identity;
    private readonly ICommandReplayGuard _replayGuard;
    private readonly TimeProvider _clock;
    private readonly ILogger? _logger;

    /// <param name="identity">This agent's identity; without it envelope commands cannot be addressed to it and are rejected.</param>
    /// <param name="replayGuard">Nonce store; defaults to an in-memory guard.</param>
    public CommandAuthenticator(
        IConfigurationService configService,
        IMachineIdentity? identity = null,
        ICommandReplayGuard? replayGuard = null,
        TimeProvider? clock = null,
        ILogger<CommandAuthenticator>? logger = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _identity = identity;
        _replayGuard = replayGuard ?? new CommandReplayGuard();
        _clock = clock ?? TimeProvider.System;
        _logger = logger;
    }

    private static readonly long MinUnixMs = DateTimeOffset.MinValue.ToUnixTimeMilliseconds();
    private static readonly long MaxUnixMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private static bool IsRepresentable(long unixMs) => unixMs >= MinUnixMs && unixMs <= MaxUnixMs;

    public CommandAuthentication Authenticate(ServerCommand command)
    {
        var result = AuthenticateCore(command);
        if (!result.Accepted)
        {
            _logger?.LogWarning("Command {Type} rejected: {Reason}", command.Type, result.Reason);
        }
        return result;
    }

    private CommandAuthentication AuthenticateCore(ServerCommand command)
    {
        var config = _configService.Config;
#if HEIMDALL_DEV
        if (string.IsNullOrEmpty(command.EnvelopeSignature) && UnsignedCommandsDevBypass.IsActive(config))
        {
            return _configService.VerifyServerSignature(Encoding.UTF8.GetBytes(command.Payload ?? string.Empty), command.Signature)
                ? CommandAuthentication.Accept("unsigned command accepted by the development switch AllowUnsignedCommands")
                : CommandAuthentication.Reject("signature verification failed");
        }
#endif

        if (string.IsNullOrEmpty(command.EnvelopeSignature))
        {
            if (!config.AllowLegacyCommandSignatures)
            {
                return CommandAuthentication.Reject("the command carries no envelope signature and AllowLegacyCommandSignatures is off");
            }
            return _configService.VerifyServerSignature(Encoding.UTF8.GetBytes(command.Payload ?? string.Empty), command.Signature)
                ? CommandAuthentication.Accept("legacy payload-only signature (AllowLegacyCommandSignatures)")
                : CommandAuthentication.Reject("legacy signature verification failed");
        }

        var ownIdentifier = _identity?.MachineIdentifier;
        if (string.IsNullOrEmpty(ownIdentifier))
        {
            return CommandAuthentication.Reject("this agent's machine identifier is unknown, so the command target cannot be checked");
        }
        if (!string.Equals(command.TargetMachineIdentifier, ownIdentifier, StringComparison.Ordinal))
        {
            return CommandAuthentication.Reject($"the command was issued for machine '{command.TargetMachineIdentifier}'");
        }

        // Checked before conversion: FromUnixTimeMilliseconds throws outside the years 1-9999, and the signature
        // has not been verified yet, so these are values anyone can put on the commands topic.
        if (!IsRepresentable(command.IssuedAtUnixMs) || !IsRepresentable(command.ExpiresAtUnixMs))
        {
            return CommandAuthentication.Reject("the command's issue or expiry time is out of range");
        }

        var now = _clock.GetUtcNow();
        var issuedAt = DateTimeOffset.FromUnixTimeMilliseconds(command.IssuedAtUnixMs);
        var expiresAt = DateTimeOffset.FromUnixTimeMilliseconds(command.ExpiresAtUnixMs);
        if (expiresAt <= issuedAt || expiresAt - issuedAt > CommandEnvelope.MaxLifetime)
        {
            return CommandAuthentication.Reject("the command's validity window is empty or longer than allowed");
        }
        if (issuedAt > now + CommandEnvelope.MaxClockSkew)
        {
            return CommandAuthentication.Reject("the command was issued in the future (clock skew beyond tolerance)");
        }
        if (now > expiresAt + CommandEnvelope.MaxClockSkew)
        {
            return CommandAuthentication.Reject($"the command expired at {expiresAt:O}");
        }

        byte[] envelope;
        try
        {
            envelope = CommandEnvelope.Canonicalize(command.Type, ownIdentifier, command.Payload,
                command.IssuedAtUnixMs, command.ExpiresAtUnixMs, command.Nonce);
        }
        catch (ArgumentException ex)
        {
            return CommandAuthentication.Reject($"malformed envelope: {ex.Message}");
        }

        if (!_configService.VerifyServerSignature(envelope, command.EnvelopeSignature))
        {
            return CommandAuthentication.Reject("envelope signature verification failed");
        }
        if (!_replayGuard.TryRegister(command.Nonce, expiresAt, now))
        {
            return CommandAuthentication.Reject("the command's nonce was already used (replay)");
        }
        return CommandAuthentication.Accept("envelope signature");
    }
}
