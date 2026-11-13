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
  if (status === 403) return 'You are not allowed to send this command to agents.'
  return e?.data?.message || e?.data?.statusMessage || e?.message || fallback
}
