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

export function masterPolicyPushBody(policy: unknown, scope: MasterPolicyPushScope): MasterPolicyPushBody {
  const policyJson = JSON.stringify(policy ?? {})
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
