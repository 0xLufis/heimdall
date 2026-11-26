import type { H3Event } from 'h3'
import { getHeader } from 'h3'
import { auth } from './auth'
import { readSessionCookie } from './sessionCookie'
import { isBanActive } from './banState'

/** What better-auth's `getSession` answers: the session row and its user. */
export type RequestSession = NonNullable<Awaited<ReturnType<typeof auth.api.getSession>>>

/** Key of the memoised lookup on `event.context` (one per request). */
const SESSION_LOOKUP_KEY = '__heimdallSessionLookup'

/**
 * The Better-Auth session behind the request (cookie or `Authorization: Bearer`), looked up once per request:
 * the API guard (`03.apiAuth`), `requireUser` / `requirePolicy` and `backendAuthHeaders` /
 * `sessionOrganizationId` all read the same lookup instead of each querying the session table (a ticket
 * request used to run three). The promise is memoised, so concurrent callers in one request share it.
 *
 * `null` without a session credential, for an invalid / expired session, for a suspended user (a ban that did not
 * delete the sessions, security review r10 B-2), and when the lookup fails (the
 * caller then fails closed: 401 from the guard; backend calls carry the raw token, which the backend refuses).
 */
export function requestSession(event: H3Event): Promise<RequestSession | null> {
  const context = event?.context as Record<string, unknown> | undefined
  if (!context) return lookUpSession(event)
  const memo = context[SESSION_LOOKUP_KEY] as Promise<RequestSession | null> | undefined
  if (memo) return memo
  const lookup = lookUpSession(event)
  context[SESSION_LOOKUP_KEY] = lookup
  return lookup
}

async function lookUpSession(event: H3Event): Promise<RequestSession | null> {
  // Synthetic events (internal calls, tests) may carry no request headers at all.
  if (!event?.node?.req?.headers) return null
  if (!readSessionCookie(event) && !getHeader(event, 'authorization')) return null
  try {
    const session = (await auth.api.getSession({ headers: event.headers })) ?? null
    return session && isBanActive(session.user as { banned?: boolean | null; banExpires?: Date | null }) ? null : session
  } catch {
    return null
  }
}
