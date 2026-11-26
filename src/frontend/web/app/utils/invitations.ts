/**
 * Sign-up invitations as the UI shows them (server rules: server/utils/invitationRules.ts).
 * The app sends no e-mail: the inviter copies a one-time link and hands it over.
 */
import type { StatusTone } from '~/components/common/StatusBadge.vue'

export interface OrganisationInvitation {
  id: string
  email: string
  /** Member role inside the organisation. */
  role: string | null
  /** Heimdall role the account is created with. */
  userRole: string
  status: string
  expiresAt: string
  createdAt?: string
  inviterId?: string
  inviterName?: string | null
  /** False for invitations made without a sign-up link (they cannot create an account). */
  hasLink?: boolean
}

/** Response of creating or re-issuing an invitation: the token exists only in this response. */
export interface IssuedInvitation {
  invitation: OrganisationInvitation
  token: string
}

/** What GET /api/invitations/<token> tells the sign-up page. */
export interface InvitationPreview {
  email: string
  organizationName: string
  memberRole: string
  userRole: string
  userRoleLabel: string
  expiresAt: string
  /**
   * The invited address already has an account: its holder signs in and accepts
   * (POST /api/invitations/<token>/accept) instead of creating one. The account keeps its role.
   */
  accountExists?: boolean
}

/** What POST /api/invitations/<token>/accept answers. */
export interface AcceptedInvitation {
  success: boolean
  organizationId: string
  alreadyMember: boolean
}

export const INVITATION_QUERY_PARAM = 'invitation'

/** The link the inviter hands over. */
export function invitationLink(token: string, origin: string): string {
  return `${origin.replace(/\/+$/, '')}/auth/signup?${INVITATION_QUERY_PARAM}=${encodeURIComponent(token)}`
}

/** The sign-up page of an invitation link, as a path inside the app. */
export function invitationPath(token: string): string {
  return `/auth/signup?${INVITATION_QUERY_PARAM}=${encodeURIComponent(token)}`
}

/** The query parameter the sign-in page returns to after signing in. */
export const SIGN_IN_RETURN_PARAM = 'redirect'

/**
 * A return path the sign-in page may navigate to, or `null`: only a path inside this app (one leading
 * slash, no scheme, no `//host` or `/\host` that a browser reads as another origin, no control
 * characters), so the parameter cannot send a user elsewhere after signing in.
 */
export function safeReturnPath(raw: unknown): string | null {
  const value = Array.isArray(raw) ? raw[0] : raw
  if (typeof value !== 'string' || value.length > 2048) return null
  if (!value.startsWith('/') || value.startsWith('//') || value.startsWith('/\\')) return null
  // eslint-disable-next-line no-control-regex
  if (/[\u0000-\u001f\u007f\\]/.test(value)) return null
  return value
}

/** The sign-in page, returning to `path` afterwards. */
export function signInReturningTo(path: string): string {
  return `/auth/login?${SIGN_IN_RETURN_PARAM}=${encodeURIComponent(path)}`
}

export type InvitationState = 'pending' | 'expired' | 'accepted' | 'withdrawn'

/** A pending invitation past its expiry is shown as expired (a new link revives it). */
export function invitationState(invitation: Pick<OrganisationInvitation, 'status' | 'expiresAt'>, now: number = Date.now()): InvitationState {
  if (invitation.status === 'accepted') return 'accepted'
  if (invitation.status !== 'pending') return 'withdrawn'
  const expires = Date.parse(invitation.expiresAt)
  return Number.isFinite(expires) && expires > now ? 'pending' : 'expired'
}

export const INVITATION_STATE_INFO: Record<InvitationState, { label: string; tone: StatusTone }> = {
  pending: { label: 'Waiting', tone: 'info' },
  expired: { label: 'Expired', tone: 'warn' },
  accepted: { label: 'Accepted', tone: 'ok' },
  withdrawn: { label: 'Withdrawn', tone: 'neutral' }
}

/** Only an invitation nobody used or withdrew can get a new link or be withdrawn. */
export function invitationIsOpen(invitation: Pick<OrganisationInvitation, 'status'>): boolean {
  return invitation.status === 'pending'
}
