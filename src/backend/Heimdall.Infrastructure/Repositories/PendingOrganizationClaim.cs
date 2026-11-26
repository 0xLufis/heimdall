namespace Heimdall.Infrastructure.Repositories;

using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Entities;

/// <summary>
/// Adoption of a pre-registered client PC (security review r9 B-4, r10 A3-5). A PC an organisation user registered (by hand,
/// by MAC address change or through the Active Directory import) carries that organisation and its unconfirmed claim
/// (<see cref="ComponentLinkResolver.OrganizationClaimKey"/>) until the device first sends anything. The device's first
/// message of any kind (system report, PLC block, telemetry batch, event, lifecycle report, crash report, a quarantined
/// message) adopts the PC without an organisation; the claim stays for a system administrator to confirm. Confirming
/// (<c>ClientPcOrganizationMover</c>) removes the claim, so "organisation set and claim present" means "not adopted yet".
/// The decision does not depend on <c>LastOnline</c>: a PLC block before the first system report used to set it and so
/// skip the adoption.
/// </summary>
public static class PendingOrganizationClaim
{
    /// <summary>
    /// Adopts <paramref name="pc"/> when it still carries the claimant's organisation: clears <see cref="ClientPc.OrganizationId"/>
    /// and returns the claimed organisation (the caller saves); null when there is nothing to adopt.
    /// </summary>
    public static string? Adopt(ClientPc? pc)
    {
        if (pc?.OrganizationId == null) return null;
        var claimed = ComponentLinkResolver.OrganizationClaim(pc.SystemMetadata);
        if (claimed == null) return null;
        pc.OrganizationId = null;
        return claimed;
    }
}
