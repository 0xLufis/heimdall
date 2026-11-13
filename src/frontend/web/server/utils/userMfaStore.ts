import crypto from 'node:crypto'
import QRCode from 'qrcode'
import { and, count, eq, isNull, lt, or } from 'drizzle-orm'
import { useDb } from './db'
import { mfaBackupCode, mfaEnrollment } from '../database/drizzle/schema'
import { decryptField, encryptField, keyedDigest } from './fieldEncryption'
import { generateBase32Secret, matchTotpTimeStep, TOTP_DIGITS, TOTP_STEP_SECONDS } from './totp'
import { createDrizzleEventsProvider } from './studioEventsProvider'

export { generateBase32Secret, generateTotpCode, verifyTotpCode } from './totp'

/**
 * TOTP enrollments of Heimdall accounts, persisted in `auth.mfa_enrollment` / `auth.mfa_backup_code`
 * (they used to live in Nitro memory and vanished on every restart).
 *
 * - Secrets are stored AES-256-GCM encrypted, bound to the user id (`fieldEncryption.ts`).
 * - Backup codes are stored as keyed digests and shown exactly once: at setup and on regeneration.
 *   Each works once; consuming one is a single conditional UPDATE, so two parallel requests cannot
 *   both use it.
 * - A TOTP code is accepted once: the matched time step is recorded and that step and earlier ones
 *   are refused afterwards.
 * - A setup in progress lives in the `pending_*` columns for {@link PENDING_SETUP_TTL_MS}; an active
 *   enrollment keeps working until the new authenticator is verified.
 *
 * Callers pass the signed-in user's id only (`requireMfaCaller`); nothing here trusts client input
 * for whose enrollment it touches.
 */

/** Backup codes issued per setup / regeneration. */
export const BACKUP_CODE_COUNT = 10
/** How long a started setup can be completed. */
export const PENDING_SETUP_TTL_MS = 15 * 60 * 1000
/** 40 random bits per backup code (8 base32 characters). */
const BACKUP_CODE_RANDOM_BYTES = 5

/** A refusal the user can act on (wrong code, nothing to verify): routes answer 400 with the message. */
export class MfaError extends Error {
  constructor(message: string) {
    super(message)
    this.name = 'MfaError'
  }
}

export interface PendingMfaSetup {
  userId: string
  secret: string
  otpauthUrl: string
  qrCode: string
  /** Shown once; only their digests are stored. */
  backupCodes: string[]
  createdAt: number
}

export interface UserMfaState {
  userId: string
  enabled: boolean
  enrolledAt: string | null
  lastVerifiedAt: string | null
  backupCodesRemaining: number
  hasPendingSetup: boolean
}

/** `XXXX-XXXX` from 40 random bits (base32, so no 0/1/8/9 lookalikes to mistype). */
export function generateBackupCodes(n = BACKUP_CODE_COUNT): string[] {
  return Array.from({ length: n }, () => {
    const raw = generateBase32Secret(BACKUP_CODE_RANDOM_BYTES)
    return `${raw.slice(0, 4)}-${raw.slice(4)}`
  })
}

/** Upper-case, separators and spaces removed: what the user typed and what was issued compare equal. */
function normalizeBackupCode(code: string): string {
  return code.toUpperCase().replace(/[^A-Z0-9]/g, '')
}

function backupCodeDigest(userId: string, code: string): string {
  // The user id is part of the digest input, so equal codes of two users never share a digest.
  return keyedDigest(`${userId}:${normalizeBackupCode(code)}`, 'mfa-backup-code')
}

function encryptSecret(userId: string, secret: string): string {
  return encryptField(secret, 'mfa-secret', `mfa_enrollment:${userId}`)
}

function decryptSecret(userId: string, encrypted: string): string {
  return decryptField(encrypted, 'mfa-secret', `mfa_enrollment:${userId}`)
}

function toIso(value: Date | string | null | undefined): string | null {
  if (!value) return null
  return (value instanceof Date ? value : new Date(value)).toISOString()
}

async function audit(type: string, userId: string, message: string, severity: 'info' | 'success' | 'warning' = 'info'): Promise<void> {
  try {
    await createDrizzleEventsProvider().ingest({
      id: crypto.randomUUID(),
      type,
      timestamp: new Date(),
      status: 'success',
      userId,
      source: 'app',
      display: { message, severity }
    })
  } catch (err) {
    console.error('[userMfaStore] audit event failed:', (err as Error)?.message || err)
  }
}

async function loadEnrollment(userId: string) {
  const rows = await useDb().select().from(mfaEnrollment).where(eq(mfaEnrollment.userId, userId)).limit(1)
  return rows[0]
}

async function countUnusedBackupCodes(userId: string): Promise<number> {
  const rows = await useDb()
    .select({ n: count() })
    .from(mfaBackupCode)
    .where(and(eq(mfaBackupCode.userId, userId), isNull(mfaBackupCode.usedAt)))
  return Number(rows[0]?.n ?? 0)
}

function isPendingValid(pendingCreatedAt: Date | string | null | undefined): boolean {
  if (!pendingCreatedAt) return false
  return Date.now() - new Date(pendingCreatedAt).getTime() < PENDING_SETUP_TTL_MS
}

export async function getUserMfaState(userId: string): Promise<UserMfaState> {
  const rec = await loadEnrollment(userId)
  const hasPendingSetup = Boolean(rec?.pendingSecretEncrypted) && isPendingValid(rec?.pendingCreatedAt)
  if (!rec || !rec.enabled) {
    return { userId, enabled: false, enrolledAt: null, lastVerifiedAt: null, backupCodesRemaining: 0, hasPendingSetup }
  }
  return {
    userId,
    enabled: true,
    enrolledAt: toIso(rec.enrolledAt),
    lastVerifiedAt: toIso(rec.lastVerifiedAt),
    backupCodesRemaining: await countUnusedBackupCodes(userId),
    hasPendingSetup
  }
}

/** Starts (or restarts) a setup: new secret and backup codes, stored as pending until verified. */
export async function initiateMfaSetup(userId: string, email: string): Promise<PendingMfaSetup> {
  const secret = generateBase32Secret()
  const label = encodeURIComponent(email || userId)
  const otpauthUrl = `otpauth://totp/Heimdall:${label}?secret=${secret}&issuer=Heimdall&algorithm=SHA1&digits=${TOTP_DIGITS}&period=${TOTP_STEP_SECONDS}`
  const qrCode = await QRCode.toDataURL(otpauthUrl, {
    margin: 2,
    width: 256,
    color: { dark: '#1e232a', light: '#ffffff' }
  })
  const backupCodes = generateBackupCodes()
  const now = new Date()
  const pending = {
    pendingSecretEncrypted: encryptSecret(userId, secret),
    pendingBackupCodeDigests: JSON.stringify(backupCodes.map(code => backupCodeDigest(userId, code))),
    pendingCreatedAt: now
  }

  await useDb()
    .insert(mfaEnrollment)
    .values({ userId, enabled: false, ...pending })
    .onConflictDoUpdate({ target: mfaEnrollment.userId, set: { ...pending, updatedAt: now } })

  return { userId, secret, otpauthUrl, qrCode, backupCodes, createdAt: now.getTime() }
}

/** Completes a setup with a code from the new authenticator: the pending secret becomes active. */
export async function verifyAndEnableMfa(userId: string, code: string) {
  const rec = await loadEnrollment(userId)
  const pendingSecret = rec?.pendingSecretEncrypted
  if (!rec || !pendingSecret || !isPendingValid(rec.pendingCreatedAt)) {
    throw new MfaError('No pending MFA setup found. Please restart the setup process.')
  }

  // Only a valid RFC 6238 code for the pending secret; there is no bypass code in any environment.
  const step = matchTotpTimeStep(decryptSecret(userId, pendingSecret), code)
  if (step === null) {
    throw new MfaError('Invalid verification code. Please check your authenticator app and try again.')
  }

  const digests: string[] = JSON.parse(rec.pendingBackupCodeDigests || '[]')
  const now = new Date()
  await useDb().transaction(async (tx) => {
    const updated = await tx.update(mfaEnrollment)
      .set({
        enabled: true,
        secretEncrypted: pendingSecret,
        enrolledAt: now,
        lastVerifiedAt: now,
        lastUsedTimeStep: step,
        pendingSecretEncrypted: null,
        pendingBackupCodeDigests: null,
        pendingCreatedAt: null,
        updatedAt: now
      })
      // Same pending secret as read above: a setup restarted meanwhile is not activated by this code.
      .where(and(eq(mfaEnrollment.userId, userId), eq(mfaEnrollment.pendingSecretEncrypted, pendingSecret)))
      .returning({ userId: mfaEnrollment.userId })
    if (updated.length === 0) {
      throw new MfaError('The MFA setup changed meanwhile. Please restart the setup process.')
    }
    await tx.delete(mfaBackupCode).where(eq(mfaBackupCode.userId, userId))
    if (digests.length > 0) {
      await tx.insert(mfaBackupCode).values(digests.map(codeDigest => ({ id: crypto.randomUUID(), userId, codeDigest })))
    }
  })
  await audit('mfa.enabled', userId, 'Authenticator app MFA enabled', 'success')

  return {
    success: true,
    enabled: true,
    enrolledAt: now.toISOString(),
    lastVerifiedAt: now.toISOString(),
    backupCodesRemaining: digests.length
  }
}

/** Re-verifies an enrolled user with a TOTP code or an unused backup code. */
export async function verifyMfaChallenge(userId: string, code: string) {
  const rec = await loadEnrollment(userId)
  // Nothing to verify against: an unenrolled user can never pass a challenge.
  if (!rec || !rec.enabled || !rec.secretEncrypted) {
    throw new MfaError('MFA is not enabled for this user.')
  }
  const db = useDb()
  const now = new Date()

  // 1. TOTP (no bypass code in any environment), each time step once.
  const step = matchTotpTimeStep(decryptSecret(userId, rec.secretEncrypted), code)
  if (step !== null) {
    const accepted = await db.update(mfaEnrollment)
      .set({ lastUsedTimeStep: step, lastVerifiedAt: now, updatedAt: now })
      .where(and(
        eq(mfaEnrollment.userId, userId),
        or(isNull(mfaEnrollment.lastUsedTimeStep), lt(mfaEnrollment.lastUsedTimeStep, step))
      ))
      .returning({ userId: mfaEnrollment.userId })
    if (accepted.length === 0) {
      throw new MfaError('This authentication code was already used. Wait for the next code.')
    }
    return { success: true, lastVerifiedAt: now.toISOString(), usedBackupCode: false }
  }

  // 2. Backup code: consumed atomically, so it works exactly once.
  if (normalizeBackupCode(code).length > 0) {
    const consumed = await db.update(mfaBackupCode)
      .set({ usedAt: now })
      .where(and(
        eq(mfaBackupCode.userId, userId),
        eq(mfaBackupCode.codeDigest, backupCodeDigest(userId, code)),
        isNull(mfaBackupCode.usedAt)
      ))
      .returning({ id: mfaBackupCode.id })
    if (consumed.length > 0) {
      await db.update(mfaEnrollment).set({ lastVerifiedAt: now, updatedAt: now }).where(eq(mfaEnrollment.userId, userId))
      const backupCodesRemaining = await countUnusedBackupCodes(userId)
      await audit('mfa.backup_code_used', userId, `MFA backup code used (${backupCodesRemaining} left)`, 'warning')
      return { success: true, lastVerifiedAt: now.toISOString(), usedBackupCode: true, backupCodesRemaining }
    }
  }

  throw new MfaError('Invalid authentication code or backup recovery code.')
}

export async function disableUserMfa(userId: string) {
  const db = useDb()
  const removed = await db.delete(mfaEnrollment).where(eq(mfaEnrollment.userId, userId)).returning({ enabled: mfaEnrollment.enabled })
  await db.delete(mfaBackupCode).where(eq(mfaBackupCode.userId, userId))
  if (removed[0]?.enabled) await audit('mfa.disabled', userId, 'Authenticator app MFA disabled', 'warning')
  return { success: true, enabled: false }
}

/** Replaces every backup code; the new codes are returned once and only their digests are kept. */
export async function regenerateBackupCodes(userId: string): Promise<string[]> {
  const rec = await loadEnrollment(userId)
  if (!rec || !rec.enabled) {
    throw new MfaError('MFA is not enabled.')
  }
  const codes = generateBackupCodes()
  await useDb().transaction(async (tx) => {
    await tx.delete(mfaBackupCode).where(eq(mfaBackupCode.userId, userId))
    await tx.insert(mfaBackupCode).values(codes.map(code => ({ id: crypto.randomUUID(), userId, codeDigest: backupCodeDigest(userId, code) })))
  })
  await audit('mfa.backup_codes_regenerated', userId, 'MFA backup codes regenerated')
  return codes
}

/** Unused backup codes of an enrolled user (the codes themselves cannot be shown again). */
export async function getBackupCodesRemaining(userId: string): Promise<number> {
  const rec = await loadEnrollment(userId)
  if (!rec || !rec.enabled) return 0
  return countUnusedBackupCodes(userId)
}
