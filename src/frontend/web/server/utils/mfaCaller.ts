import type { H3Event } from 'h3'
import { createError } from 'h3'
import { requireUser, type AuthorizedUser } from './authz'
import { MfaError } from './userMfaStore'

/**
 * The account an `/api/user/mfa/*` call acts on: always the signed-in caller (401 without a
 * session). A `userId` in the body or query is accepted only when it names that same account, so
 * nobody can enroll, challenge, read backup codes of or disable MFA for somebody else.
 */
export async function requireMfaCaller(event: H3Event, requestedUserId?: unknown): Promise<AuthorizedUser> {
  const user = await requireUser(event)
  if (requestedUserId !== undefined && requestedUserId !== null && requestedUserId !== '' && String(requestedUserId) !== user.id) {
    throw createError({ statusCode: 403, statusMessage: 'Forbidden: MFA can only be managed for your own account.' })
  }
  return user
}

/**
 * Maps a refusal the user can act on ({@link MfaError}: wrong code, nothing pending) to a 400 with
 * its message. Anything else (database down, encryption key missing) stays a 500 without details.
 */
export function rethrowMfaError(err: unknown): never {
  if (err instanceof MfaError) {
    throw createError({ statusCode: 400, message: err.message })
  }
  throw err
}
