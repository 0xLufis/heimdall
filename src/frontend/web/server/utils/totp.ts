import crypto from 'node:crypto'

/**
 * RFC 6238 TOTP (SHA-1, 6 digits, 30-second steps - what every authenticator app defaults to) and
 * RFC 4648 base32. Pure functions; enrollment storage is in `userMfaStore.ts`.
 */

const BASE32_ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567'
export const TOTP_STEP_SECONDS = 30
export const TOTP_DIGITS = 6
/** Steps accepted either side of the current one (clock drift between phone and server). */
export const TOTP_DRIFT_STEPS = 1
const SECRET_BYTES = 20

export function generateBase32Secret(length = SECRET_BYTES): string {
  const bytes = crypto.randomBytes(length)
  let bits = 0
  let value = 0
  let output = ''
  for (let i = 0; i < bytes.length; i++) {
    value = (value << 8) | bytes[i]!
    bits += 8
    while (bits >= 5) {
      output += BASE32_ALPHABET[(value >>> (bits - 5)) & 31]
      bits -= 5
    }
  }
  if (bits > 0) {
    output += BASE32_ALPHABET[(value << (5 - bits)) & 31]
  }
  return output
}

function base32ToBuffer(base32: string): Buffer {
  const clean = base32.toUpperCase().replace(/=+$/, '').replace(/\s+/g, '')
  let bits = 0
  let value = 0
  const bytes: number[] = []
  for (let i = 0; i < clean.length; i++) {
    const idx = BASE32_ALPHABET.indexOf(clean[i]!)
    if (idx === -1) continue
    value = (value << 5) | idx
    bits += 5
    if (bits >= 8) {
      bytes.push((value >>> (bits - 8)) & 255)
      bits -= 8
    }
  }
  return Buffer.from(bytes)
}

/** The RFC 6238 time step `offset` steps from now. */
export function currentTimeStep(offset = 0, nowMs = Date.now()): number {
  return Math.floor(nowMs / 1000 / TOTP_STEP_SECONDS) + offset
}

function codeForStep(secret: string, timeStep: number): string {
  const buffer = Buffer.alloc(8)
  buffer.writeBigInt64BE(BigInt(timeStep), 0)
  const hmac = crypto.createHmac('sha1', base32ToBuffer(secret)).update(buffer).digest()
  const offset = hmac[hmac.length - 1]! & 0xf
  const binary =
    ((hmac[offset]! & 0x7f) << 24) |
    ((hmac[offset + 1]! & 0xff) << 16) |
    ((hmac[offset + 2]! & 0xff) << 8) |
    (hmac[offset + 3]! & 0xff)
  return (binary % 10 ** TOTP_DIGITS).toString().padStart(TOTP_DIGITS, '0')
}

/** The code an authenticator shows now (`timeStepWindow` steps away from the current step). */
export function generateTotpCode(secret: string, timeStepWindow = 0): string {
  return codeForStep(secret, currentTimeStep(timeStepWindow))
}

/**
 * The time step the code belongs to (within the allowed drift), or `null` when it matches none.
 * Callers store the step and refuse it (and earlier ones) next time, so a code works only once.
 */
export function matchTotpTimeStep(secret: string, token: string): number | null {
  if (!secret || !token) return null
  const cleaned = token.trim().replace(/\s+/g, '')
  if (!/^\d+$/.test(cleaned)) return null
  for (let window = -TOTP_DRIFT_STEPS; window <= TOTP_DRIFT_STEPS; window++) {
    const step = currentTimeStep(window)
    const expected = codeForStep(secret, step)
    if (expected.length === cleaned.length && crypto.timingSafeEqual(Buffer.from(expected), Buffer.from(cleaned))) {
      return step
    }
  }
  return null
}

export function verifyTotpCode(secret: string, token: string): boolean {
  return matchTotpTimeStep(secret, token) !== null
}
