namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The write capability of a PLC driver, implemented only by drivers that can write into the Heimdall bridge function
/// block (<c>FB_HeimdallTelemetryBridge</c>, docs/plc): today the ADS driver. Every other driver has no writer, so a
/// write to it is refused. Writes never reach an arbitrary PLC symbol: only the scalar members of the bridge's
/// <c>stCommand</c> (<see cref="Configuration.AdsDriverOptions.BridgeInstance"/>).
/// </summary>
public interface IPlcWriter
{
    /// <summary>
    /// Writes <paramref name="value"/> (a <see cref="double"/> or a <see cref="bool"/>) to one scalar member of the
    /// bridge's command inbox, named by its path inside <c>stCommand</c> (<c>nCommand</c>, <c>fParam[0]</c>). Never
    /// throws for a refusal or an ADS error: the result says what happened.
    /// </summary>
    Task<PlcWriteResult> WriteCommandMemberAsync(string memberPath, object? value, CancellationToken cancellationToken);

    /// <summary>
    /// Sends one command through the inbox: refuses while the previous request is not acknowledged by the block
    /// (<c>nAckRequestId</c>), then writes <c>fParam[0..3]</c> (missing parameters as 0), <c>nCommand</c> and
    /// <c>nRequestId</c> (previous + 1, never 0) last, as separate ADS writes. Every target is checked before the first
    /// write, so a refusal writes nothing.
    /// </summary>
    Task<PlcWriteResult> SendCommandAsync(double command, IReadOnlyList<double> parameters, CancellationToken cancellationToken);
}

/// <summary>Outcome of a PLC write.</summary>
/// <param name="Accepted">The value (every value of a command) was written.</param>
/// <param name="Attempted">Something was sent to the PLC; false for a refusal, which writes nothing.</param>
/// <param name="Reason">Why the write was refused or failed (null when accepted).</param>
/// <param name="Target">The PLC instance path written (or that would have been written), when known.</param>
/// <param name="RequestId">The request id of a command (<see cref="IPlcWriter.SendCommandAsync"/>), when one was chosen.</param>
public sealed record PlcWriteResult(bool Accepted, bool Attempted, string? Reason, string? Target = null, uint? RequestId = null)
{
    public const string OutcomeAccepted = "accepted";
    public const string OutcomeRefused = "refused";
    public const string OutcomeFailed = "failed";

    /// <summary><c>accepted</c>, <c>failed</c> (sent, but the PLC or the connection answered with an error) or <c>refused</c>.</summary>
    public string Outcome => Accepted ? OutcomeAccepted : Attempted ? OutcomeFailed : OutcomeRefused;

    public static PlcWriteResult Refused(string reason, string? target = null) => new(false, false, reason, target);
}
