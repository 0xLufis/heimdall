import { realOrganizationId } from './tenantRows'

/**
 * An organisation's unconfirmed claim on a client PC (`systemMetadata.OrganizationClaim`, backend
 * `ComponentLinkResolver.OrganizationClaimKey`, security review r9 B-4). An organisation user's pre-registration (or
 * MAC address change of a PC that never reported) is only a claim: the device's first report adopts the PC without an
 * organisation and keeps the claim until a system administrator assigns the PC
 * (`PUT /api/v1/ClientPc/{id}/organization`, which removes the claim; before the first report it confirms it up front).
 */
export interface OrganizationClaim {
  organizationId: string
  /** ISO instant of the claim, null when the stored claim has none. */
  claimedAt: string | null
}

/** The claim stored in a client PC's `systemMetadata`, or null when there is none (or it is malformed). */
export function organizationClaimOf(systemMetadata: unknown): OrganizationClaim | null {
  if (!systemMetadata || typeof systemMetadata !== 'object' || Array.isArray(systemMetadata)) return null
  const claim = (systemMetadata as Record<string, unknown>).OrganizationClaim
  if (!claim || typeof claim !== 'object' || Array.isArray(claim)) return null
  const { organizationId, claimedAt } = claim as Record<string, unknown>
  const org = realOrganizationId(organizationId)
  if (!org) return null
  return { organizationId: org, claimedAt: typeof claimedAt === 'string' && claimedAt ? claimedAt : null }
}

/**
 * What the viewer is shown about a claim:
 *  - `confirm`: a system administrator (backend policy `SystemAdministration`) may confirm it by assigning the PC to
 *    the claiming organisation;
 *  - `wait`: a member of the claiming organisation sees that it waits for that confirmation;
 *  - null: no claim, or a viewer of another organisation (nothing to say to them).
 * `adopted` is true when the device has reported and the PC is now without an organisation (read-only for tenants);
 * false while the PC still belongs to the claiming organisation and has not reported.
 */
export type OrganizationClaimView = OrganizationClaim & { action: 'confirm' | 'wait'; adopted: boolean }

export function organizationClaimView(
  pc: { organizationId?: string | null; systemMetadata?: unknown } | null | undefined,
  viewer: { systemAdministrator: boolean; organizationId: string | null | undefined }
): OrganizationClaimView | null {
  const claim = organizationClaimOf(pc?.systemMetadata)
  if (!pc || !claim) return null
  const owner = realOrganizationId(pc.organizationId)
  // The backend removes the claim when the PC is assigned; a claim next to another organisation is stale.
  if (owner && owner !== claim.organizationId) return null
  const adopted = owner === null
  if (viewer.systemAdministrator) return { ...claim, action: 'confirm', adopted }
  if (realOrganizationId(viewer.organizationId) === claim.organizationId) return { ...claim, action: 'wait', adopted }
  return null
}
