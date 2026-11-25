namespace Heimdall.Backend.Api.Services.Pki;

/// <summary>
/// Sends the current trust bundle (<see cref="PkiService.GetTrustBundlePemAsync"/>) to edge agents as a signed
/// <c>SET_MASTER_POLICY</c> command that carries only <c>TrustedCaCertificatesPem</c> (the agent merges it into its
/// configuration, other settings stay).
/// </summary>
public interface ITrustBundleDistributor
{
    /// <summary>True when commands can be signed (<c>HEIMDALL_MASTER_PRIVATE_KEY</c>, or a temporary development key).</summary>
    bool CanDistribute { get; }

    /// <summary>
    /// Queues the bundle for the client PCs of <paramref name="organizationId"/>, or of every organization with
    /// <paramref name="allOrganizations"/>. An undelivered earlier bundle command for the same client PC is replaced.
    /// Throws <see cref="InvalidOperationException"/> when commands cannot be signed.
    /// </summary>
    Task<TrustBundlePushResult> QueueAsync(string? organizationId, bool allOrganizations, string actor, CancellationToken cancellationToken = default);

    /// <summary>
    /// After a trust-store change (import, disable, enable, new or completed Heimdall CA): queues the bundle for every
    /// organization's agents, since the trust store is global. Never throws; logs when commands cannot be signed.
    /// </summary>
    Task<TrustBundlePushResult?> QueueAfterTrustChangeAsync(string reason, string actor, CancellationToken cancellationToken = default);
}

/// <summary>The trust store holds no trusted CA; nothing is pushed (an empty bundle would clear the agents' trust).</summary>
public sealed class TrustBundleEmptyException : InvalidOperationException
{
    public TrustBundleEmptyException() : base("The trust store holds no trusted CA certificate; nothing to push.") { }
}

/// <summary>Outcome of a trust bundle push: commands queued, client PCs skipped (no machine identifier), bundle hash.</summary>
public sealed record TrustBundlePushResult(int DispatchedCount, int SkippedCount, int ReplacedCount, string? OrganizationId, string BundleSha256);
