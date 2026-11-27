import { auth } from '../../utils/auth'
import { defineEventHandler, toWebRequest } from 'h3'
import { hasJsonBody, isPasswordSignIn, pinForwardedFor, recordSignInOutcome, signInAttemptOf, signInRetryAfter, SIGN_IN_LIMIT_MESSAGE } from '../../utils/signInAttemptGuard'
import { withoutBannedSession } from '../../utils/banState'

/**
 * better-auth-studio's event plugin looks the session up by `body.token` before every sign-out.
 * Better-Auth clients send no token in the body, so that lookup ran with an undefined value, the
 * query failed and sign-out answered 500 - leaving the session row (and the cookie) in place.
 * Supplying the caller's own session token (or an empty one when there is no session) lets the
 * hook run; sign-out itself still only acts on the session cookie.
 */
async function withSignOutToken(req: Request): Promise<Request> {
  let token = ''
  try {
    const session = await auth.api.getSession({ headers: req.headers })
    token = session?.session?.token || ''
  } catch {
    // no session: sign-out just clears the cookie
  }
  const headers = new Headers(req.headers)
  headers.set('content-type', 'application/json')
  headers.delete('content-length')
  return new Request(req.url, { method: req.method, headers, body: JSON.stringify({ token }) })
}

/** Path of better-auth's session read, which the route guard (app/middleware/auth.global.ts) calls on load. */
const GET_SESSION_PATH = '/get-session'

/**
 * The answer to a `get-session` call that failed in the BFF (the session store did not answer): a 503 the
 * route guard tells apart from "no session" (`200 null`), so a database hiccup shows a retryable error
 * instead of signing the user out. Never `200 null`: that would read as a sign-out.
 */
function sessionCheckFailedResponse(): Response {
  return new Response(JSON.stringify({ message: 'The session could not be checked: the sign-in service is unavailable.' }), {
    status: 503,
    headers: { 'Content-Type': 'application/json', 'Retry-After': '5' }
  })
}

export default defineEventHandler(async (event) => {
  const isGetSession = (event.path || '').includes(GET_SESSION_PATH)
  try {
    // Better-Auth's rate limit keys on this address (security review r10 B-1): never the client's own header.
    pinForwardedFor(event)
    let req = toWebRequest(event)
    if (isPasswordSignIn(req.method, event.path || '')) {
      if (!hasJsonBody(req)) {
        return new Response(JSON.stringify({ code: 'UNSUPPORTED_MEDIA_TYPE', message: 'Sign-in takes a JSON body.' }), {
          status: 415,
          headers: { 'Content-Type': 'application/json' }
        })
      }
      const attempt = signInAttemptOf(event, await req.clone().json().catch(() => null))
      const wait = signInRetryAfter(attempt)
      if (wait > 0) {
        return new Response(JSON.stringify({ code: 'TOO_MANY_ATTEMPTS', message: SIGN_IN_LIMIT_MESSAGE }), {
          status: 429,
          headers: { 'Content-Type': 'application/json', 'Retry-After': String(wait) }
        })
      }
      const res = await auth.handler(req)
      recordSignInOutcome(attempt, res.status)
      return res
    }
    if (req.method === 'POST' && /\/sign-out\/?(\?|$)/.test(event.path || '')) {
      req = await withSignOutToken(req)
    }
    const res = await auth.handler(req)
    // No session means "no active organisation" to the organisation client (useActiveOrganization), not an
    // error to report: a 401 here is the signed-out state, which the guard has already handled.
    if (res.status === 401 && (event.path || '').includes('/organization/get-full-organization')) {
      return new Response(JSON.stringify(null), {
        status: 200,
        headers: { 'Content-Type': 'application/json' }
      })
    }
    if (res.status >= 500 && isGetSession) {
      console.warn(`[auth] get-session failed with ${res.status}; answering 503`)
      return sessionCheckFailedResponse()
    }
    return isGetSession ? await withoutBannedSession(res) : res
  } catch (err) {
    if (isGetSession) {
      console.warn('[auth] get-session failed:', (err as Error)?.message || err)
      return sessionCheckFailedResponse()
    }
    throw err
  }
})
