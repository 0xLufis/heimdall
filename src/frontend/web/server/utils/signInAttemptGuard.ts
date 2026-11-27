import type { H3Event } from 'h3'
import { SlidingWindowAttemptRateLimiter, type IAttemptRateLimiter } from './attemptRateLimiter'
import { trustedClientAddress } from './forwardedFor'

/**
 * Password sign-in limits (security review r10 B-1). Better-Auth's own limiter (production only: 3 sign-in requests
 * per 10 s) keys on the client address it reads from `X-Forwarded-For`, which the client chose (unlimited guessing
 * with a new value per request) or, without the header, on one bucket for everybody (one client locked everyone
 * out). The BFF now gives Better-Auth the address it determined itself ({@link trustedClientAddress}) and counts
 * failed password sign-ins per account and per address here, in every build.
 *
 * In-memory per Nitro process, like the MFA limiter (`mfaAttemptGuard.ts`): with several instances each enforces
 * its own budget.
 */

/** Wrong passwords one account may receive per window, from any address. */
export const SIGN_IN_MAX_FAILURES_PER_ACCOUNT = 10
/** Wrong passwords one client address may send per window, across accounts. */
export const SIGN_IN_MAX_FAILURES_PER_ADDRESS = 30
export const SIGN_IN_FAILURE_WINDOW_MS = 15 * 60 * 1000

/** Better-Auth's password sign-in paths (below `/api/auth`). */
const PASSWORD_SIGN_IN_PATHS = ['/sign-in/email', '/sign-in/username']

const accountLimiter: IAttemptRateLimiter = new SlidingWindowAttemptRateLimiter({ maxFailures: SIGN_IN_MAX_FAILURES_PER_ACCOUNT, windowMs: SIGN_IN_FAILURE_WINDOW_MS })
const addressLimiter: IAttemptRateLimiter = new SlidingWindowAttemptRateLimiter({ maxFailures: SIGN_IN_MAX_FAILURES_PER_ADDRESS, windowMs: SIGN_IN_FAILURE_WINDOW_MS })

/** The same answer for every refused attempt, whether or not the account exists. */
export const SIGN_IN_LIMIT_MESSAGE = 'Too many failed sign-in attempts. Try again later.'

/** The Better-Auth path of an `/api/auth/...` request path, without query. */
function authPath(requestPath: string): string {
  const path = requestPath.split('?')[0] ?? ''
  const index = path.indexOf('/api/auth')
  return index >= 0 ? path.slice(index + '/api/auth'.length).replace(/\/+$/, '') : path
}

/**
 * Whether a password sign-in carries a JSON body. Better-Auth also parses form bodies, which the account key cannot be
 * read from, so a form sign-in would skip the per-account limit; the app sends JSON only, so anything else is refused.
 */
export function hasJsonBody(req: Request): boolean {
  return /^application\/([a-z0-9.+-]*\+)?json/i.test(req.headers.get('content-type') || '')
}

export function isPasswordSignIn(method: string, requestPath: string): boolean {
  return method.toUpperCase() === 'POST' && PASSWORD_SIGN_IN_PATHS.includes(authPath(requestPath))
}

/**
 * The account key of a sign-in body: the normalised value of the field the route signs in with (`email` or
 * `username`); `null` without one. Only that field: Better-Auth ignores the other, so a client could otherwise put a
 * new `email` beside the victim's `username` on every attempt and never reach the account's limit.
 */
export function signInAccountKey(body: unknown, field: 'email' | 'username'): string | null {
  const data = body && typeof body === 'object' ? body as Record<string, unknown> : {}
  const raw = data[field]
  const value = typeof raw === 'string' ? raw.trim().toLowerCase() : ''
  return value ? `${field}:${value.slice(0, 320)}` : null
}

export interface SignInAttempt {
  accountKey: string | null
  addressKey: string
}

/** Seconds until the attempt may be made, or 0 when it may be made now. */
export function signInRetryAfter(attempt: SignInAttempt): number {
  const keys: Array<[IAttemptRateLimiter, string]> = [[addressLimiter, attempt.addressKey]]
  if (attempt.accountKey) keys.push([accountLimiter, attempt.accountKey])
  let wait = 0
  for (const [limiter, key] of keys) {
    const decision = limiter.check(key)
    if (!decision.allowed) wait = Math.max(wait, decision.retryAfterSeconds)
  }
  return wait
}

/** Records the outcome of a password sign-in: a refusal (401 / 403) counts, a success clears the account. */
export function recordSignInOutcome(attempt: SignInAttempt, status: number): void {
  if (status >= 200 && status < 300) {
    if (attempt.accountKey) accountLimiter.reset(attempt.accountKey)
    return
  }
  if (status === 401 || status === 403) {
    addressLimiter.recordFailure(attempt.addressKey)
    if (attempt.accountKey) accountLimiter.recordFailure(attempt.accountKey)
  }
}

export function signInAttemptOf(event: H3Event, body: unknown): SignInAttempt {
  const field = authPath(event.path || '') === '/sign-in/username' ? 'username' : 'email'
  return { accountKey: signInAccountKey(body, field), addressKey: `address:${trustedClientAddress(event) ?? 'unknown'}` }
}

/**
 * Gives Better-Auth the client address the BFF determined (one value, so Better-Auth uses it) instead of the
 * `X-Forwarded-For` the client sent. Without a socket (internal calls) the header is removed.
 */
export function pinForwardedFor(event: H3Event): void {
  const address = trustedClientAddress(event)
  const headers = event.node?.req?.headers
  if (headers) {
    if (address) headers['x-forwarded-for'] = address
    else delete headers['x-forwarded-for']
  }
  const webHeaders = (event as { headers?: Headers }).headers
  if (webHeaders && typeof webHeaders.set === 'function') {
    if (address) webHeaders.set('x-forwarded-for', address)
    else webHeaders.delete('x-forwarded-for')
  }
}

/** Test hook: forget every recorded failure. */
export function resetSignInAttemptLimits(): void {
  accountLimiter.clear()
  addressLimiter.clear()
}
