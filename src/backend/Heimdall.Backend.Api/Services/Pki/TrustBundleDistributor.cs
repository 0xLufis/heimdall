using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.Pki;

/// <inheritdoc />
public sealed class TrustBundleDistributor : ITrustBundleDistributor
{
    /// <summary>Command type agents apply as a configuration merge.</summary>
    public const string CommandType = "SET_MASTER_POLICY";

    /// <summary>Start of every trust-bundle-only payload (identifies undelivered bundle commands to replace).</summary>
    public const string PayloadPrefix = "{\"TrustedCaCertificatesPem\":";

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly PkiService _pki;
    private readonly ICommandSigner? _signer;
    private readonly ILogger<TrustBundleDistributor> _logger;

    public TrustBundleDistributor(IDbContextFactory<AppDbContext> dbFactory, PkiService pki, ILogger<TrustBundleDistributor> logger, ICommandSigner? signer = null)
    {
        _dbFactory = dbFactory;
        _pki = pki;
        _logger = logger;
        _signer = signer;
    }

    public bool CanDistribute => _signer is { CanSign: true };

    /// <summary>The command payload for <paramref name="bundlePem"/>.</summary>
    public static string Payload(string bundlePem) => JsonSerializer.Serialize(new Dictionary<string, string> { ["TrustedCaCertificatesPem"] = bundlePem });

    public async Task<TrustBundlePushResult> QueueAsync(string? organizationId, bool allOrganizations, string actor, CancellationToken cancellationToken = default)
    {
        if (_signer is not { CanSign: true } signer) throw new InvalidOperationException("Command signing is unavailable: HEIMDALL_MASTER_PRIVATE_KEY is not configured.");
        if (!allOrganizations && string.IsNullOrWhiteSpace(organizationId)) throw new ArgumentException("An organization or allOrganizations is required.");

        var bundle = await _pki.GetTrustBundlePemAsync();
        // An empty bundle would clear the agents' trusted CAs (plugin signatures could no longer be verified).
        if (string.IsNullOrWhiteSpace(bundle)) throw new TrustBundleEmptyException();
        var payload = Payload(bundle);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bundle))).ToLowerInvariant();

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var targets = await db.ClientPcs.AsNoTracking().IgnoreQueryFilters()
            .Where(p => allOrganizations || p.OrganizationId == organizationId)
            .Select(p => new { p.Id, p.MachineIdentifier, p.OrganizationId })
            .ToListAsync(cancellationToken);
        var reachable = targets.Where(t => !string.IsNullOrWhiteSpace(t.MachineIdentifier)).ToList();
        var ids = reachable.Select(t => t.Id).ToList();

        // A newer bundle supersedes one the agent has not fetched yet.
        var stale = await db.QueuedAgentCommands.IgnoreQueryFilters()
            .Where(c => !c.IsProcessed && c.Type == CommandType && ids.Contains(c.ClientPcId) && c.Payload.StartsWith(PayloadPrefix))
            .ToListAsync(cancellationToken);
        db.QueuedAgentCommands.RemoveRange(stale);

        var now = DateTimeOffset.UtcNow;
        var createdBy = string.IsNullOrWhiteSpace(actor) ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(actor, 255);
        db.QueuedAgentCommands.AddRange(reachable.Select(t => signer.Sign(new QueuedAgentCommand
        {
            ClientPcId = t.Id,
            OrganizationId = t.OrganizationId,
            Type = CommandType,
            Payload = payload,
            CreatedBy = createdBy,
            CreatedAt = now
        }, t.MachineIdentifier!)));
        await db.SaveChangesAsync(cancellationToken);

        var scope = allOrganizations ? null : organizationId;
        _logger.LogInformation("{Actor} queued trust bundle {Hash} for {Count} agents of {Scope} ({Skipped} without machine identifier, {Replaced} undelivered bundles replaced)",
            actor, hash[..12], reachable.Count, scope ?? "every organization", targets.Count - reachable.Count, stale.Count);
        return new TrustBundlePushResult(reachable.Count, targets.Count - reachable.Count, stale.Count, scope, hash);
    }

    public async Task<TrustBundlePushResult?> QueueAfterTrustChangeAsync(string reason, string actor, CancellationToken cancellationToken = default)
    {
        if (!CanDistribute)
        {
            _logger.LogWarning("Trust store changed ({Reason}) but command signing is unavailable; agents keep their trust bundle until it is pushed (POST certificatemanagement/trust-bundle/push).", reason);
            return null;
        }
        try
        {
            return await QueueAsync(null, allOrganizations: true, actor, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Trust bundle distribution after {Reason} failed", reason);
            return null;
        }
    }
}
