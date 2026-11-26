import { afterEach, beforeAll, beforeEach, describe, expect, it } from 'vitest'
import { useDb } from '~~/server/utils/db'
import * as hbSchema from '~~/server/database/drizzle/schema'
import { openTestDatabase, truncateTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS } from '~~/vitest.database'
import {
  disableUserMfa,
  getBackupCodesRemaining,
  getUserMfaState,
  initiateMfaSetup,
  MfaError,
  regenerateBackupCodes,
  verifyAndEnableMfa,
  verifyMfaChallenge
} from '~~/server/utils/userMfaStore'
// The TOTP helpers are exported from totp.ts only (userMfaStore no longer re-exports them).
import { generateTotpCode } from '~~/server/utils/totp'
import { decryptField, encryptField, keyedDigest } from '~~/server/utils/fieldEncryption'

/**
 * MFA enrollments live in auth.mfa_enrollment / auth.mfa_backup_code (they used to be a Nitro Map
 * lost on restart). Secrets are encrypted at rest, backup codes stored as keyed digests only.
 */
const USER_ID = 'usr-mfa-persist'
const ORIGINAL_ENV = { ...process.env }

async function rows() {
  const db = useDb()
  return {
    enrollments: await db.select().from(hbSchema.mfaEnrollment),
    backupCodes: await db.select().from(hbSchema.mfaBackupCode)
  }
}

beforeAll(openTestDatabase, TEST_DATABASE_STARTUP_TIMEOUT_MS)

beforeEach(async () => {
  await truncateTestDatabase()
  await useDb().insert(hbSchema.user).values({ id: USER_ID, name: 'Persisted', email: 'persist@factory.test' })
})

afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
})

describe('MFA enrollment persistence', () => {
  it('runs the whole lifecycle against the database', async () => {
    expect((await getUserMfaState(USER_ID)).enabled).toBe(false)

    const setup = await initiateMfaSetup(USER_ID, 'persist@factory.test')
    expect(setup.backupCodes).toHaveLength(10)
    expect(setup.qrCode).toContain('data:image/png;base64')
    expect((await getUserMfaState(USER_ID)).hasPendingSetup).toBe(true)

    await expect(verifyAndEnableMfa(USER_ID, '00000x')).rejects.toBeInstanceOf(MfaError)
    const enabled = await verifyAndEnableMfa(USER_ID, generateTotpCode(setup.secret))
    expect(enabled).toMatchObject({ success: true, enabled: true, backupCodesRemaining: 10 })

    const state = await getUserMfaState(USER_ID)
    expect(state).toMatchObject({ enabled: true, backupCodesRemaining: 10, hasPendingSetup: false })

    // TOTP: next step accepted once, then refused (replay)
    const next = generateTotpCode(setup.secret, 1)
    expect((await verifyMfaChallenge(USER_ID, next)).usedBackupCode).toBe(false)
    await expect(verifyMfaChallenge(USER_ID, next)).rejects.toThrow(/already used/)

    // Backup code: lower case and without dash still matches, works once
    const code = setup.backupCodes[0]!
    const used = await verifyMfaChallenge(USER_ID, code.replace('-', '').toLowerCase())
    expect(used).toMatchObject({ usedBackupCode: true, backupCodesRemaining: 9 })
    await expect(verifyMfaChallenge(USER_ID, code)).rejects.toThrow(/Invalid authentication code/)

    const fresh = await regenerateBackupCodes(USER_ID)
    expect(fresh).toHaveLength(10)
    expect(await getBackupCodesRemaining(USER_ID)).toBe(10)
    await expect(verifyMfaChallenge(USER_ID, setup.backupCodes[1]!)).rejects.toBeInstanceOf(MfaError)

    await disableUserMfa(USER_ID)
    expect((await getUserMfaState(USER_ID)).enabled).toBe(false)
    expect(await rows()).toEqual({ enrollments: [], backupCodes: [] })
  })

  it('stores neither the secret nor the backup codes in clear text', async () => {
    const setup = await initiateMfaSetup(USER_ID, 'persist@factory.test')
    await verifyAndEnableMfa(USER_ID, generateTotpCode(setup.secret))
    const { enrollments, backupCodes } = await rows()
    const stored = JSON.stringify({ enrollments, backupCodes })
    expect(stored).not.toContain(setup.secret)
    for (const code of setup.backupCodes) {
      expect(stored).not.toContain(code)
      expect(stored).not.toContain(code.replace('-', ''))
    }
    expect(enrollments[0]!.secretEncrypted).toMatch(/^v1\./)
    expect(backupCodes).toHaveLength(10)
  })

  it('keeps an active enrollment working while a new setup is pending', async () => {
    const first = await initiateMfaSetup(USER_ID, 'persist@factory.test')
    await verifyAndEnableMfa(USER_ID, generateTotpCode(first.secret))
    const second = await initiateMfaSetup(USER_ID, 'persist@factory.test')
    expect(second.secret).not.toBe(first.secret)
    // Old authenticator still passes; the new one only after verification
    expect((await verifyMfaChallenge(USER_ID, generateTotpCode(first.secret, 1))).success).toBe(true)
    await verifyAndEnableMfa(USER_ID, generateTotpCode(second.secret))
    expect((await getUserMfaState(USER_ID)).enabled).toBe(true)
  })

  it('refuses challenges for unenrolled users and has no bypass code', async () => {
    for (const code of ['123456', 'abcdef', '000000']) {
      await expect(verifyMfaChallenge(USER_ID, code)).rejects.toThrow(/not enabled/)
    }
    await expect(verifyMfaChallenge('never-enrolled', '000000')).rejects.toThrow(/not enabled/)
    await expect(verifyAndEnableMfa(USER_ID, '123456')).rejects.toThrow(/No pending MFA setup/)
  })

  it('deletes the enrollment with the user (foreign key cascade)', async () => {
    const setup = await initiateMfaSetup(USER_ID, 'persist@factory.test')
    await verifyAndEnableMfa(USER_ID, generateTotpCode(setup.secret))
    await useDb().delete(hbSchema.user)
    expect(await rows()).toEqual({ enrollments: [], backupCodes: [] })
  })
})

describe('field encryption (HEIMDALL_ENCRYPTION_KEY)', () => {
  it('round-trips and binds the ciphertext to its context', () => {
    const encrypted = encryptField('JBSWY3DPEHPK3PXP', 'mfa-secret', 'mfa_enrollment:a')
    expect(encrypted).not.toContain('JBSWY3DPEHPK3PXP')
    expect(decryptField(encrypted, 'mfa-secret', 'mfa_enrollment:a')).toBe('JBSWY3DPEHPK3PXP')
    expect(() => decryptField(encrypted, 'mfa-secret', 'mfa_enrollment:b')).toThrow()
    expect(() => decryptField(encrypted, 'mfa-backup-code', 'mfa_enrollment:a')).toThrow()
  })

  it('derives keys from the configured key', () => {
    process.env.HEIMDALL_ENCRYPTION_KEY = 'a'.repeat(40)
    const one = keyedDigest('code', 'mfa-backup-code')
    process.env.HEIMDALL_ENCRYPTION_KEY = 'b'.repeat(40)
    expect(keyedDigest('code', 'mfa-backup-code')).not.toBe(one)
  })

  it('fails closed outside development: missing or short key', () => {
    delete process.env.VITEST
    process.env.NODE_ENV = 'production'
    delete process.env.HEIMDALL_ENCRYPTION_KEY
    expect(() => encryptField('x', 'mfa-secret', 'ctx')).toThrow(/HEIMDALL_ENCRYPTION_KEY/)
    process.env.HEIMDALL_ENCRYPTION_KEY = 'too-short'
    expect(() => encryptField('x', 'mfa-secret', 'ctx')).toThrow(/at least 32/)
    // A key that was committed to the repository (security review r9 S2): refused outside development.
    process.env.HEIMDALL_ENCRYPTION_KEY = 'Heimdall_AES256_GCM_Staging_Key_2026_Secure32B!'
    expect(() => encryptField('x', 'mfa-secret', 'ctx')).toThrow(/published/)
    process.env.HEIMDALL_ENCRYPTION_KEY = 'p'.repeat(32)
    expect(encryptField('x', 'mfa-secret', 'ctx')).toMatch(/^v1\./)
  })
})
