import { certificatePemProblem, countPemCertificates } from './pki'
import { masterPolicyPushBody, type MasterPolicyPushBody, type MasterPolicyPushScope } from './masterPolicyPush'

/**
 * The agent trust bundle (`AgentConfig.TrustedCaCertificatesPem`): the CA certificates an agent
 * verifies plugin signatures against. It reaches agents as a signed configuration change: one agent
 * through `UPDATE_CONFIG`, a whole organisation (or every organisation) through the signed
 * `SET_MASTER_POLICY` fan-out. Both merge only the properties they name onto the agent's
 * configuration (`ConfigurationService.MergeOnto`), so the patch below changes nothing else.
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

/** Body of `POST systemsettings/push-agent-master-policy` carrying only the trust bundle. */
export function trustBundlePushBody(pem: string, scope: MasterPolicyPushScope): MasterPolicyPushBody {
  return masterPolicyPushBody(trustBundleConfigPatch(pem), scope)
}

/** One line for the push result. */
export function describeTrustBundlePush(
  res: { dispatchedCount?: number; skippedCount?: number } | null | undefined,
  scope: MasterPolicyPushScope,
  pem: string
): string {
  const target = scope.kind === 'all-organizations' ? 'every organisation' : 'the active organisation'
  const skipped = res?.skippedCount ? ` (${res.skippedCount} without machine identifier skipped)` : ''
  return `Trust bundle (${countPemCertificates(pem)} CA certificates) queued for ${res?.dispatchedCount ?? 0} edge agents of ${target}${skipped}.`
}
