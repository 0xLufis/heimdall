import { defineEventHandler, readBody, createError } from 'h3'
import { reconcileRolesFromDirectory, enforceReadOnlyAdPolicy, resetReconciliationState } from '../../utils/adSyncReconciler'
import { requirePolicy } from '../../utils/authz'
import { isExplicitDevMode } from '../../utils/devMode'

/**
 * Sample directory groups and local users, used when the body omits them: dev builds with dev
 * features on only (`__HEIMDALL_DEV__` drops the literals from a production build). Elsewhere the
 * caller must send both lists (400): this route has no directory connection of its own, and used
 * to reconcile these invented people in every build.
 */
const DEV_SAMPLE_UPSTREAM_GROUPS: any[] | null = __HEIMDALL_DEV__ ? [
  {
    groupName: 'Factory Engineers',
    members: [
      { userId: 'usr-eng-001', userName: 'Istvan Kovacs' },
      { userId: 'usr-eng-002', userName: 'Anna Szabo' }
    ]
  },
  {
    groupName: 'Maintenance Team',
    members: [
      { userId: 'usr-tech-001', userName: 'Gabor Varga' },
      { userId: 'usr-tech-002', userName: 'Peter Nagy' }
    ]
  },
  {
    groupName: 'Plant Operators',
    members: [
      { userId: 'usr-op-001', userName: 'Zoltan Kiss' }
    ]
  }
] : null

const DEV_SAMPLE_LOCAL_USERS: any[] | null = __HEIMDALL_DEV__ ? [
  { userId: 'usr-eng-001', userName: 'Istvan Kovacs', currentRole: 'Engineer' },
  { userId: 'usr-eng-002', userName: 'Anna Szabo', currentRole: 'Operator' },
  { userId: 'usr-tech-001', userName: 'Gabor Varga', currentRole: 'Technician' },
  { userId: 'usr-tech-002', userName: 'Peter Nagy', currentRole: 'Engineer' },
  { userId: 'usr-op-001', userName: 'Zoltan Kiss', currentRole: 'Operator' }
] : null

/**
 * Reconciles local roles against directory groups (read-only towards AD). Changes the BFF's
 * reconciliation state and reports every user's role mapping, so it needs the ItAdministration
 * policy (IT administrators, or Heimdall administrators under the pseudo-IT-admin delegation).
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ItAdministration')
  const body = await readBody(event) || {}

  // Validate read-only policy enforcement
  if (!enforceReadOnlyAdPolicy('read')) {
    throw createError({
      statusCode: 403,
      statusMessage: 'AD write operations are prohibited. Heimdall enforces strict read-only directory synchronization.'
    })
  }

  const forceRefresh = body.forceRefresh === true
  const preserveLocalOverrides = body.preserveLocalOverrides !== false

  const useDevSamples = __HEIMDALL_DEV__ && isExplicitDevMode()
  const upstreamGroups = Array.isArray(body.upstreamGroups) ? body.upstreamGroups : (useDevSamples ? DEV_SAMPLE_UPSTREAM_GROUPS : null)
  const localUsers = Array.isArray(body.localUsers) ? body.localUsers : (useDevSamples ? DEV_SAMPLE_LOCAL_USERS : null)
  if (!upstreamGroups || !localUsers) {
    throw createError({
      statusCode: 400,
      statusMessage: 'upstreamGroups and localUsers are required: send the directory groups and the local users to reconcile.'
    })
  }

  if (forceRefresh) {
    resetReconciliationState()
  }

  const result = reconcileRolesFromDirectory(upstreamGroups, localUsers, {
    forceRefresh,
    preserveLocalOverrides
  })

  return {
    success: true,
    reconciliation: result,
    policy: {
      mode: 'ReadOnly',
      writeBackProhibited: true,
      ssot: 'ActiveDirectory'
    }
  }
})
