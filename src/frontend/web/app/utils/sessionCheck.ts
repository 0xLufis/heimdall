import { fetchErrorStatus } from './fetchError'

/** HTTP status the route guard reports when the session could not be checked (`/api/auth/get-session` failed). */
export const SESSION_CHECK_FAILED_STATUS = 503

/** What the route guard learned from `GET /api/auth/get-session`. */
export type SessionCheck<U = unknown>
  = | { kind: 'signed-in'; user: U }
    | { kind: 'signed-out' }
    /** The session could not be checked (the BFF or its database failed, no answer): retry, not sign in again. */
    | { kind: 'failed'; status?: number }

/** The shape better-auth's `authClient.getSession()` resolves to (`{ data, error }`, never both). */
export interface GetSessionResult<U> {
  data?: { session?: unknown; user?: U } | null
  error?: { status?: number } | null
}

/**
 * Classifies the outcome of `authClient.getSession()`: a session is "signed in"; no session or a 401 / 403 is
 * "signed out"; any other error (a 5xx, which `/api/auth/get-session` answers when it cannot read the session
 * store, or no answer at all) is "failed", so a database hiccup does not look like a sign-out.
 *
 * @param result what `getSession()` resolved to, or `undefined` when it threw
 * @param thrown what it threw, if it did (a network failure)
 */
export function classifySessionCheck<U>(result: GetSessionResult<U> | null | undefined, thrown?: unknown): SessionCheck<U> {
  if (thrown !== undefined) {
    const status = fetchErrorStatus(thrown)
    return status === 401 || status === 403 ? { kind: 'signed-out' } : { kind: 'failed', status }
  }
  const error = result?.error
  if (error) {
    const status = typeof error.status === 'number' ? error.status : undefined
    return status === 401 || status === 403 ? { kind: 'signed-out' } : { kind: 'failed', status }
  }
  const data = result?.data
  if (data?.session && data.user) return { kind: 'signed-in', user: data.user }
  return { kind: 'signed-out' }
}
