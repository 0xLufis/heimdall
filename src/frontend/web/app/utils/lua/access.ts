/**
 * Run-as identity and access requests of Lua scripts (backend 16ead82), as the UI words them.
 *
 * A script runs as its last editor. Inside a run each write needs the right the REST API asks for
 * the same write; when the run-as user lacks one, the script's owner files an access request, and
 * the approved request is a grant for the script as it is (its source).
 */
import type { StatusTone } from '~/components/common/StatusBadge.vue'
import type { LuaAccessRequest, LuaAccessRequestStatus, LuaAccessRight } from '~/types/lua'

/** How the built-in identity of premade scripts is named when the backend sends no name. */
export const SYSTEM_RUN_AS_NAME = 'System'

/**
 * Who a script (or schedule) runs as, for lists and property rows: the system identity, a user (with
 * the id to link to), or nobody. The system identity is not an account, so it never gets a user link.
 */
export function runAsSummary(source: { runAsUserId?: string | null; runAsUserName?: string | null; runAsIsSystem?: boolean } | null | undefined): { kind: 'system' | 'user' | 'none'; label: string; userId: string | null } {
  if (source?.runAsIsSystem) return { kind: 'system', label: `${source.runAsUserName || SYSTEM_RUN_AS_NAME} (built-in identity)`, userId: null }
  if (source?.runAsUserId) return { kind: 'user', label: source.runAsUserName || source.runAsUserId, userId: source.runAsUserId }
  return { kind: 'none', label: 'No run-as user (restricted)', userId: null }
}

/** Prefix of a run the backend refused before it started (result error and run history). */
export const RUN_REFUSED_PREFIX = 'Run refused:'
/** Prefix of an output line that reports a write the sandbox refused. */
export const ACCESS_LINE_PREFIX = '[access]'

interface RightInfo { label: string; allows: string }

/** What each right lets a script write (the bridge calls it guards). Unknown rights fall back to their key. */
const RIGHTS: Record<string, RightInfo> = {
  'machine_groups.write': { label: 'Machine groups', allows: 'Create and change machine groups and their members.' },
  'machines.write': { label: 'Machines', allows: 'Change stations: status, operating mode, properties.' },
  'tickets.write': { label: 'Tickets', allows: 'Create tickets, comment on them and change their state.' },
  'tasks.write': { label: 'Tasks', allows: 'Create and change tasks on the task board.' },
  'personnel_groups.write': { label: 'Personnel groups', allows: 'Change personnel groups and their members.' }
}

const POLICY_WORDS: Record<string, string> = {
  EndpointConfigManagement: 'endpoint configuration',
  MaintenanceOperations: 'maintenance operations',
  DelegationManagement: 'delegation management'
}

export const rightLabel = (right: string): string => RIGHTS[right]?.label ?? right
export const rightAllows = (right: string): string => RIGHTS[right]?.allows ?? ''
/** `EndpointConfigManagement` -> "endpoint configuration"; an unknown policy is split into words. */
export const policyWords = (policy: string): string =>
  POLICY_WORDS[policy] ?? policy.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()

/** Where a grant applies: the script's organisation, or rows without one for a global script. */
export function scopeLabel(organizationId: string | null | undefined, organizationName?: string | null): string {
  if (!organizationId) return 'Global script: rows without an organisation'
  return `Organisation ${organizationName || organizationId}`
}

/** True when the run's error says the run was refused before it started. */
export function isRunRefused(error: string | null | undefined): boolean {
  return !!error && error.trimStart().startsWith(RUN_REFUSED_PREFIX)
}

/** The reason after "Run refused:". */
export function runRefusalReason(error: string | null | undefined): string {
  return isRunRefused(error) ? error!.trimStart().slice(RUN_REFUSED_PREFIX.length).trim() : ''
}

export interface OutputLine { text: string; access: boolean }

/** Output split into lines, each flagged when it reports a refused write (`[access] ...`). */
export function outputLines(output: string | null | undefined): OutputLine[] {
  if (!output) return []
  return output.replace(/\n$/, '').split('\n').map(text => ({ text, access: text.trimStart().startsWith(ACCESS_LINE_PREFIX) }))
}

/** The refused writes of a run: its `[access]` lines without the prefix. */
export function refusedWrites(output: string | null | undefined): string[] {
  return outputLines(output).filter(l => l.access).map(l => l.text.trimStart().slice(ACCESS_LINE_PREFIX.length).trim())
}

/** True when the expiry instant has passed. */
export function isExpired(request: Pick<LuaAccessRequest, 'expiresAt'>, now: number = Date.now()): boolean {
  return !!request.expiresAt && Date.parse(request.expiresAt) <= now
}

/**
 * The state of a request in words. An approved request is a grant only while it is in force: once
 * it expired or the script's source changed it says so instead of "Approved".
 */
export function requestState(request: LuaAccessRequest, now: number = Date.now()): { label: string; tone: StatusTone } {
  const byStatus: Record<LuaAccessRequestStatus, { label: string; tone: StatusTone }> = {
    Pending: { label: 'Awaiting decision', tone: 'warn' },
    Approved: { label: 'In force', tone: 'ok' },
    Rejected: { label: 'Rejected', tone: 'bad' },
    Revoked: { label: 'Revoked', tone: 'neutral' },
    Cancelled: { label: 'Withdrawn', tone: 'neutral' },
    Invalidated: { label: 'Invalidated by an edit', tone: 'neutral' }
  }
  if (request.status === 'Approved' && !request.inForce) {
    return isExpired(request, now) ? { label: 'Expired', tone: 'neutral' } : { label: 'Not in force: source changed', tone: 'neutral' }
  }
  return byStatus[request.status] ?? { label: request.status, tone: 'neutral' }
}

/** Grants in force first, then pending requests, then the closed ones; newest first inside each. */
export function sortRequests(requests: readonly LuaAccessRequest[]): LuaAccessRequest[] {
  const rank = (r: LuaAccessRequest) => (r.status === 'Approved' && r.inForce ? 0 : r.status === 'Pending' ? 1 : 2)
  return [...requests].sort((a, b) => rank(a) - rank(b) || Date.parse(b.requestedAt) - Date.parse(a.requestedAt))
}

/**
 * Why a right cannot be requested for a script now, or '' when it can: the run-as user already holds
 * it (by a grant in force, or by role: `alreadyHeld` from `GET access-rights?scriptId=`), or a request
 * for it waits for a decision. The backend refuses these with 409; the dialog does not offer them.
 */
export function requestBlocker(right: Pick<LuaAccessRight, 'right' | 'alreadyHeld'>, existing: readonly LuaAccessRequest[] = []): string {
  if (existing.some(r => r.right === right.right && r.status === 'Approved' && r.inForce)) return 'Held: granted to this script.'
  if (right.alreadyHeld) return 'Held: the run-as user already has this right.'
  if (existing.some(r => r.right === right.right && r.status === 'Pending')) return 'A request is waiting for a decision.'
  return ''
}

/** True when the right is held already (as opposed to merely waiting for a decision). */
export function rightIsHeld(right: Pick<LuaAccessRight, 'right' | 'alreadyHeld'>, existing: readonly LuaAccessRequest[] = []): boolean {
  return !!right.alreadyHeld || existing.some(r => r.right === right.right && r.status === 'Approved' && r.inForce)
}

/** Requests that an edit of the script's source would invalidate: grants in force and pending requests. */
export function invalidatedByEdit(requests: readonly LuaAccessRequest[]): LuaAccessRequest[] {
  return requests.filter(r => (r.status === 'Approved' && r.inForce) || r.status === 'Pending')
}

/** Inserts or replaces a request by id (hub event, action result). */
export function upsertRequest(list: readonly LuaAccessRequest[], request: LuaAccessRequest): LuaAccessRequest[] {
  const index = list.findIndex(r => r.id === request.id)
  if (index < 0) return [request, ...list]
  // A hub event carries no per-viewer decision flags: keep the ones this viewer was given.
  const previous = list[index]!
  const merged: LuaAccessRequest = {
    ...request,
    canDecide: request.canDecide ?? (request.status === 'Pending' ? previous.canDecide : null),
    cannotDecideReason: request.cannotDecideReason ?? (request.status === 'Pending' ? previous.cannotDecideReason : null)
  }
  return list.map((r, i) => (i === index ? merged : r))
}

export const REASON_MIN = 10
export const REASON_MAX = 2000

/** Why the reason cannot be sent yet, or null. */
export function reasonError(reason: string): string | null {
  const length = reason.trim().length
  if (length < REASON_MIN) return `Say why the script needs it (at least ${REASON_MIN} characters).`
  if (length > REASON_MAX) return `Keep the reason under ${REASON_MAX} characters.`
  return null
}

export type LuaAccessActionKind = 'approve' | 'reject' | 'revoke' | 'cancel'

export interface LuaAccessActionOption {
  action: LuaAccessActionKind
  label: string
  /** Shown disabled, with `reason` as the explanation. */
  disabled: boolean
  reason: string
}

/** The viewer as the action rules need it. */
export interface LuaAccessViewer {
  userId?: string | null
  /** Holds SystemAdministration or OrganizationManagement by role: may revoke grants (the server checks the organisation). */
  mayManage: boolean
}

/**
 * The actions a request offers the viewer. A pending request: approve / reject, enabled by the
 * server's `canDecide` (disabled with `cannotDecideReason` otherwise), and withdraw for its
 * requester. A grant in force: revoke, for its requester and for managers / platform administrators.
 * Closed requests offer nothing.
 */
export function requestActions(request: LuaAccessRequest, viewer: LuaAccessViewer): LuaAccessActionOption[] {
  const own = !!viewer.userId && viewer.userId === request.requestedByUserId
  if (request.status === 'Pending') {
    const blocked = request.canDecide === true ? '' : (request.cannotDecideReason || 'You may not decide this request.')
    const actions: LuaAccessActionOption[] = [
      { action: 'approve', label: 'Approve', disabled: !!blocked, reason: blocked },
      { action: 'reject', label: 'Reject', disabled: !!blocked, reason: blocked }
    ]
    if (own) actions.push({ action: 'cancel', label: 'Withdraw', disabled: false, reason: '' })
    return actions
  }
  if (request.status === 'Approved' && request.inForce) {
    const allowed = own || viewer.mayManage
    return [{
      action: 'revoke', label: 'Revoke', disabled: !allowed,
      reason: allowed ? '' : 'Only the requester, a manager of the script\'s organisation or a platform administrator revokes a grant.'
    }]
  }
  return []
}

/** "Expires 2026-12-01 08:00", "No expiry", or "Expired …". */
export function expiryText(request: Pick<LuaAccessRequest, 'expiresAt' | 'status'>, format: (iso: string) => string, now: number = Date.now()): string {
  if (request.status !== 'Approved') return ''
  if (!request.expiresAt) return 'No expiry'
  return `${isExpired(request, now) ? 'Expired' : 'Expires'} ${format(request.expiresAt)}`
}
