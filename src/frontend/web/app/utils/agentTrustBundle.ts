import { countLabel } from './plural'
import { certificatePemProblem } from './pki'

/**
 * The agent trust bundle (`AgentConfig.TrustedCaCertificatesPem`): the CA certificates an agent
 * verifies plugin signatures against. It reaches agents as a signed configuration change: one agent
 * through `UPDATE_CONFIG`, a whole organisation (or every organisation) through the backend's
 * `POST certificatemanagement/trust-bundle/push` (signed `SET_MASTER_POLICY` carrying only this
 * property; trust-store changes push it automatically). Both merge only the properties they name
 * onto the agent's configuration (`ConfigurationService.MergeOnto`).
 */

export const TRUST_BUNDLE_CONFIG_KEY = 'TrustedCaCertificatesPem'

/** Why `pem` cannot be sent to agents as their trust bundle, or `null`. */
export function trustBundleProblem(pem: unknown): string | null {
  return certificatePemProblem(pem, 'The trust bundle')
}

/** The configuration patch that sets the agent trust bundle (PEM blocks normalised to LF, one trailing newline). */
export function trustBundleConfigPatch(pem: string): Record<string, string> {
  return { [TRUST_BUNDLE_CONFIG_KEY]: `${pem.replace(/\r\n/g, '\n').trim()}\n` }
}

/** Answer of the backend's `POST certificatemanagement/trust-bundle/push` (`TrustBundlePushResult`). */
export interface TrustBundlePushResult {
  dispatchedCount: number
  skippedCount: number
  /** Queued pushes of an older bundle this one replaced. */
  replacedCount: number
  organizationId: string | null
  bundleSha256: string
}

/** Body of `POST certificatemanagement/trust-bundle/push`: platform administrators name an organisation or all; tenants send nothing. */
export function trustBundlePushRequest(options: { allOrganizations?: boolean; organizationId?: string | null }): Record<string, unknown> {
  if (options.allOrganizations) return { allOrganizations: true }
  const organizationId = options.organizationId?.trim()
  return organizationId ? { organizationId } : {}
}

/** One line for the push result. */
export function describeTrustBundlePush(res: Partial<TrustBundlePushResult> | null | undefined, allOrganizations = false): string {
  const target = allOrganizations ? 'every organisation' : res?.organizationId ? `organisation ${res.organizationId}` : 'the active organisation'
  const skipped = res?.skippedCount ? ` (${res.skippedCount} without machine identifier skipped)` : ''
  const replaced = res?.replacedCount ? `; ${countLabel(res.replacedCount, 'older queued bundle')} replaced` : ''
  const sha = res?.bundleSha256 ? ` [sha256 ${res.bundleSha256.slice(0, 12)}…]` : ''
  return `Trust bundle${sha} queued for ${res?.dispatchedCount ?? 0} edge agents of ${target}${skipped}${replaced}.`
}
