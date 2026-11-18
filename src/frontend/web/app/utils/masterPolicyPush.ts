/**
 * Body of `POST /api/v1/systemsettings/push-agent-master-policy` (backend `PushMasterPolicyDto`).
 * The backend signs the policy per agent and queues it for one organisation's client PCs: the
 * caller's active organisation unless `organizationId` names another; every organisation's agents
 * only with an explicit `allOrganizations: true` (platform administrators). Never both.
 */
export type MasterPolicyPushScope = { kind: 'active-organization' } | { kind: 'organization'; organizationId: string } | { kind: 'all-organizations' }

export interface MasterPolicyPushBody {
  policyJson: string
  organizationId?: string
  allOrganizations?: true
}

/**
 * The master policy's keys that are agent settings (`AgentConfig`, any case). The agent refuses a SET_MASTER_POLICY that
 * names anything else, as a whole ("... are not settings of this agent version; nothing was changed"), and a template
 * stored before settings were removed (egress limit, delta evaluation algorithm, deadband) still holds them.
 */
export const MASTER_POLICY_AGENT_SETTINGS = [
  'configSchemaVersion', 'enforceHardwareBinding', 'spoolEncryptionMode', 'telemetryPayloadEncryption', 'allowRemoteExecution',
  'piiScrubberStrictLevel', 'maxSpoolDiskMb', 'maxMemoryMb', 'heartbeatIntervalSeconds'
] as const

/** The policy with only its agent settings (see {@link MASTER_POLICY_AGENT_SETTINGS}). */
export function masterPolicyAgentSettings(policy: unknown): Record<string, unknown> {
  if (!policy || typeof policy !== 'object' || Array.isArray(policy)) return {}
  const known = new Set<string>(MASTER_POLICY_AGENT_SETTINGS.map(k => k.toLowerCase()))
  return Object.fromEntries(Object.entries(policy as Record<string, unknown>).filter(([key]) => known.has(key.toLowerCase())))
}

export function masterPolicyPushBody(policy: unknown, scope: MasterPolicyPushScope): MasterPolicyPushBody {
  const policyJson = JSON.stringify(masterPolicyAgentSettings(policy))
  if (scope.kind === 'all-organizations') return { policyJson, allOrganizations: true }
  if (scope.kind === 'organization' && scope.organizationId.trim()) return { policyJson, organizationId: scope.organizationId.trim() }
  return { policyJson }
}

/** `{ dispatchedCount, skippedCount }` of the push answer as one line for the settings page. */
export function describeMasterPolicyPush(res: { dispatchedCount?: number; skippedCount?: number; organizationId?: string | null } | null | undefined, scope: MasterPolicyPushScope): string {
  const target = scope.kind === 'all-organizations' ? 'every organisation' : 'the active organisation'
  const skipped = res?.skippedCount ? ` (${res.skippedCount} without machine identifier skipped)` : ''
  return `Master policy saved and queued for ${res?.dispatchedCount ?? 0} edge agents of ${target}${skipped}.`
}
