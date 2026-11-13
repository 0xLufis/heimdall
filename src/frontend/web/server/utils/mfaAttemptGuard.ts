import type { H3Event } from 'h3'
import { createError, getRequestIP, setResponseHeader } from 'h3'
import { SlidingWindowAttemptRateLimiter, type IAttemptRateLimiter } from './attemptRateLimiter'
import { MfaError } from './userMfaStore'

/** Wrong MFA codes one account may submit per window (a 6-digit TOTP has 10^6 values). */
export const MFA_MAX_FAILURES_PER_USER = 5
/** Wrong MFA codes one client address may submit per window, across accounts. */
export const MFA_MAX_FAILURES_PER_IP = 20
export const MFA_FAILURE_WINDOW_MS = 15 * 60 * 1000

const userLimiter: IAttemptRateLimiter = new SlidingWindowAttemptRateLimiter({
  maxFailures: MFA_MAX_FAILURES_PER_USER,
  windowMs: MFA_FAILURE_WINDOW_MS
})
const ipLimiter: IAttemptRateLimiter = new SlidingWindowAttemptRateLimiter({
  maxFailures: MFA_MAX_FAILURES_PER_IP,
  windowMs: MFA_FAILURE_WINDOW_MS
})

/**
 * The address the request came from. The socket address only: `X-Forwarded-For` is client
 * controlled unless a trusted proxy rewrites it, and trusting it would let a caller rotate
 * addresses to dodge the per-IP budget (the per-user budget holds either way).
 */
function clientAddress(event: H3Event): string {
  try {
    return getRequestIP(event) || 'unknown'
  } catch {
    // Synthetic events (internal calls, tests) carry no socket.
    return 'unknown'
  }
}

/**
 * Runs one MFA code check (`verify`) under the per-user and per-IP failed-attempt limits:
 * 429 with `Retry-After` while either is exhausted; a wrong code ({@link MfaError}) counts against
 * both; a correct code clears the user's count.
 */
export async function withMfaAttemptLimit<T>(event: H3Event, userId: string, verify: () => Promise<T>): Promise<T> {
  const userKey = `user:${userId}`
  const ipKey = `ip:${clientAddress(event)}`
  for (const [limiter, key] of [[userLimiter, userKey], [ipLimiter, ipKey]] as const) {
    const decision = limiter.check(key)
    if (!decision.allowed) {
      setResponseHeader(event, 'Retry-After', String(decision.retryAfterSeconds))
      throw createError({
        statusCode: 429,
        message: `Too many wrong authentication codes. Try again in ${decision.retryAfterSeconds} seconds.`
      })
    }
  }
  try {
    const result = await verify()
    userLimiter.reset(userKey)
    return result
  } catch (err) {
    if (err instanceof MfaError) {
      userLimiter.recordFailure(userKey)
      ipLimiter.recordFailure(ipKey)
    }
    throw err
  }
}

/** Test hook: forget every recorded failure. */
export function resetMfaAttemptLimits(): void {
  userLimiter.clear()
  ipLimiter.clear()
}
