/**
 * Failed-attempt limiter for brute-forceable secrets (MFA codes): a key that collects
 * `maxFailures` failures inside `windowMs` is locked until the oldest of those failures leaves the
 * window. Successful attempts clear the key, so a user who mistypes once is not punished later.
 *
 * In-memory (per Nitro process). One BFF instance is the supported deployment; with several
 * instances each enforces its own budget, so the effective limit is multiplied by the instance count.
 */
export interface AttemptLimitDecision {
  allowed: boolean
  /** Seconds until the key accepts attempts again (0 when allowed). */
  retryAfterSeconds: number
}

export interface IAttemptRateLimiter {
  /** Whether the key may make another attempt now. Does not count an attempt. */
  check(key: string, now?: number): AttemptLimitDecision
  /** Records one failed attempt for the key. */
  recordFailure(key: string, now?: number): void
  /** Forgets the key's failures (after a successful attempt). */
  reset(key: string): void
  /** Forgets every key. */
  clear(): void
}

export interface AttemptRateLimiterOptions {
  maxFailures: number
  windowMs: number
  /** Upper bound on tracked keys, so a flood of distinct keys cannot grow memory without limit. */
  maxKeys?: number
}

const DEFAULT_MAX_TRACKED_KEYS = 10_000
const MS_PER_SECOND = 1000

export class SlidingWindowAttemptRateLimiter implements IAttemptRateLimiter {
  private readonly failures = new Map<string, number[]>()
  private readonly maxKeys: number

  constructor(private readonly options: AttemptRateLimiterOptions) {
    this.maxKeys = options.maxKeys ?? DEFAULT_MAX_TRACKED_KEYS
  }

  check(key: string, now = Date.now()): AttemptLimitDecision {
    const recent = this.prune(key, now)
    if (recent.length < this.options.maxFailures) return { allowed: true, retryAfterSeconds: 0 }
    const oldest = recent[recent.length - this.options.maxFailures]!
    const retryAfterMs = Math.max(0, oldest + this.options.windowMs - now)
    return { allowed: false, retryAfterSeconds: Math.max(1, Math.ceil(retryAfterMs / MS_PER_SECOND)) }
  }

  recordFailure(key: string, now = Date.now()): void {
    const recent = this.prune(key, now)
    recent.push(now)
    this.failures.delete(key)
    this.failures.set(key, recent)
    if (this.failures.size > this.maxKeys) {
      // Map iteration order is insertion order: drop the least recently failing key.
      const oldestKey = this.failures.keys().next().value
      if (oldestKey !== undefined) this.failures.delete(oldestKey)
    }
  }

  reset(key: string): void {
    this.failures.delete(key)
  }

  clear(): void {
    this.failures.clear()
  }

  private prune(key: string, now: number): number[] {
    const list = this.failures.get(key)
    if (!list) return []
    const recent = list.filter(t => now - t < this.options.windowMs)
    if (recent.length === 0) this.failures.delete(key)
    else this.failures.set(key, recent)
    return recent
  }
}
