import { asFetchError, fetchErrorStatus } from './fetchError'

/**
 * Client PCs without an organisation (auto-registered, unassigned: they may belong to any organisation) are controlled
 * by system administrators only (backend `OrganizationlessClientPcControl`, SECURITY_AND_COMPLIANCE.md section 9.1a):
 * `GET ClientPc/{id}/remote-access` (remote sessions, also through the BFF gateway), `AgentCommand/*`,
 * `POST ClientPc/{id}/snapshot` answer 403 (`AccessDenied` with the backend's refusal text), a plugin push 404, for
 * everyone else. These helpers let the remote entry points say so instead of a generic "not allowed", and disable the
 * control up front where the PC's organisation is known.
 */

/** What the entry points show for such a PC. */
export const ORGANIZATIONLESS_CONTROL_HINT =
  'Only system administrators can control a client PC that has no organisation. Assign it to an organisation first.'

/**
 * A distinctive part of the backend's refusal text (`OrganizationlessClientPcControl.RefusalMessage`); a test pins it
 * against the C# source.
 */
export const ORGANIZATIONLESS_REFUSAL_MARKER = 'client PC without an organisation'

/** True when the PC's organisation is known to be none (`null` or empty); `undefined` means not known. */
export function knownWithoutOrganization(organizationId: string | null | undefined): boolean {
  return organizationId !== undefined && !(typeof organizationId === 'string' && organizationId.trim())
}

/**
 * False only when the PC is known to have no organisation and the caller is not a system administrator
 * (`canAdministerSystem`): the backend would refuse. An unknown organisation (`undefined`) is left to the backend.
 */
export function mayControlClientPc(organizationId: string | null | undefined, canAdministerSystem: boolean): boolean {
  return canAdministerSystem || !knownWithoutOrganization(organizationId)
}

/**
 * {@link ORGANIZATIONLESS_CONTROL_HINT} when `caught` is the backend's refusal for a PC without an organisation: a 403
 * carrying its refusal text, or (where the text is lost, e.g. the gateway's own words) a 403 for a PC known to have
 * no organisation; with `statuses` also those (a plugin push answers 404 for such a PC). Null otherwise.
 */
export function organizationlessRefusalMessage(
  caught: unknown,
  organizationId?: string | null,
  statuses: readonly number[] = [403]
): string | null {
  const status = fetchErrorStatus(caught)
  if (status === undefined || !statuses.includes(status)) return null
  const e = asFetchError(caught)
  const texts = [e.data?.message, e.data?.Message, e.data?.statusMessage, e.statusMessage, e.message]
  if (texts.some(t => typeof t === 'string' && t.toLowerCase().includes(ORGANIZATIONLESS_REFUSAL_MARKER.toLowerCase()))) {
    return ORGANIZATIONLESS_CONTROL_HINT
  }
  return knownWithoutOrganization(organizationId) ? ORGANIZATIONLESS_CONTROL_HINT : null
}
