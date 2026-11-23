import { restrictedAgentConfigKeys } from '~/utils/agentConfigUpdatePolicy'
import { TRUST_BUNDLE_CONFIG_KEY } from '~/utils/agentTrustBundle'
import { organizationlessRefusalMessage } from '~/utils/organizationlessControl'
import { fetchErrorMessage } from '~/utils/fetchError'

/** HTTP status the backend answers when it cannot sign agent commands (no HEIMDALL_MASTER_PRIVATE_KEY). */
export const COMMAND_SIGNING_UNAVAILABLE_STATUS = 503

/**
 * A user-facing message for a failed agent-command request (`$fetch` error). Commands are signed by
 * the backend; when it has no signing key it refuses with 503, which is a server configuration
 * problem, not a network or permission one.
 */
export function describeAgentCommandError(err: unknown, fallback = 'Failed to queue the agent command.'): string {
  const e = err as { statusCode?: number; status?: number; data?: { message?: string; statusMessage?: string }; message?: string } | null
  const status = e?.statusCode ?? e?.status
  if (status === COMMAND_SIGNING_UNAVAILABLE_STATUS) {
    return 'Command signing is unavailable on the server (HEIMDALL_MASTER_PRIVATE_KEY is not configured). Agents would reject unsigned commands, so nothing was queued.'
  }
  // A client PC without an organisation: system administrators only (backend OrganizationlessClientPcControl).
  if (status === 403) return organizationlessRefusalMessage(err) ?? 'You are not allowed to send this command to agents.'
  return fetchErrorMessage(e, fallback)
}

/**
 * {@link describeAgentCommandError} for a refused `UPDATE_CONFIG` (`config` is what was sent): a 403 for settings that
 * only system administrators change remotely (trust and transport anchors, unknown keys, a trust bundle other than
 * the backend's own) says which, instead of a bare "not allowed".
 */
export function describeAgentConfigError(err: unknown, config: Record<string, unknown>, fallback?: string): string {
  const e = err as { statusCode?: number; status?: number } | null
  if ((e?.statusCode ?? e?.status) === 403) {
    const organizationless = organizationlessRefusalMessage(err)
    if (organizationless) return organizationless
    const restricted = restrictedAgentConfigKeys(config)
    if (restricted.length) {
      return `Only system administrators change these agent settings remotely: ${restricted.join(', ')}. Nothing was queued.`
    }
    if (Object.keys(config).some(key => key.toLowerCase() === TRUST_BUNDLE_CONFIG_KEY.toLowerCase())) {
      return 'Endpoint managers may send only Heimdall\'s own trust bundle ("Load Heimdall bundle"); another bundle needs a system administrator. Nothing was queued.'
    }
  }
  return describeAgentCommandError(err, fallback)
}
