import { createCipheriv, createDecipheriv, createHash, createHmac, hkdfSync, randomBytes } from 'node:crypto'
import { PUBLISHED_ENCRYPTION_KEYS } from './authSecret'

/**
 * At-rest protection for sensitive columns the BFF writes (MFA secrets, backup codes).
 *
 * The key material is HEIMDALL_ENCRYPTION_KEY, the same variable the backend uses for its encrypted
 * columns (`AppDbContext.GetEncryptionKey`): at least 32 characters. Purpose-specific 256-bit keys
 * are derived from it with HKDF-SHA-256, so the BFF's ciphertexts and digests never share a key with
 * each other or with the backend.
 *
 * Fails closed: without the variable only development and test runs fall back to the development
 * key the backend also uses; any other NODE_ENV (production, staging, unset) throws.
 *
 * Ciphertext format: `v1.<iv>.<tag>.<ciphertext>` (base64url, AES-256-GCM, 96-bit IV). A caller
 * passes an `associatedData` context (e.g. the user id) that is authenticated but not stored, so a
 * ciphertext copied to another row does not decrypt.
 */

const MIN_KEY_LENGTH = 32
const IV_BYTES = 12
const KEY_BYTES = 32
const CIPHERTEXT_VERSION = 'v1'
const HKDF_SALT = 'heimdall-bff-field-protection'
/** Development / test key; identical to the backend's fallback. Never used in production. */
const DEVELOPMENT_FALLBACK_KEY = 'Heimdall_AES256_GCM_DevSecretKey_32B'

/** Purposes a derived key can serve. Add one per new use; never reuse a purpose for another use. */
export type FieldKeyPurpose = 'mfa-secret' | 'mfa-backup-code'

function allowsDevelopmentFallback(): boolean {
  const env = (process.env.NODE_ENV || '').toLowerCase()
  return process.env.VITEST === 'true' || env === 'development' || env === 'test'
}

function masterKeyMaterial(): Buffer {
  const configured = process.env.HEIMDALL_ENCRYPTION_KEY
  if (configured) {
    if (configured.length < MIN_KEY_LENGTH) {
      throw new Error(`CRITICAL SECURITY CONFIGURATION ERROR: HEIMDALL_ENCRYPTION_KEY must be at least ${MIN_KEY_LENGTH} characters long.`)
    }
    if (!allowsDevelopmentFallback() && PUBLISHED_ENCRYPTION_KEYS.includes(configured.trim())) {
      throw new Error('CRITICAL SECURITY CONFIGURATION ERROR: HEIMDALL_ENCRYPTION_KEY is a value published in the Heimdall repository; generate a new one.')
    }
    return createHash('sha256').update(configured, 'utf8').digest()
  }
  if (!allowsDevelopmentFallback()) {
    throw new Error('CRITICAL SECURITY CONFIGURATION ERROR: HEIMDALL_ENCRYPTION_KEY must be configured via environment outside development.')
  }
  return createHash('sha256').update(DEVELOPMENT_FALLBACK_KEY, 'utf8').digest()
}

function derivedKey(purpose: FieldKeyPurpose): Buffer {
  return Buffer.from(hkdfSync('sha256', masterKeyMaterial(), HKDF_SALT, `heimdall/${purpose}/v1`, KEY_BYTES))
}

export function encryptField(plaintext: string, purpose: FieldKeyPurpose, associatedData: string): string {
  const iv = randomBytes(IV_BYTES)
  const cipher = createCipheriv('aes-256-gcm', derivedKey(purpose), iv)
  cipher.setAAD(Buffer.from(associatedData, 'utf8'))
  const ciphertext = Buffer.concat([cipher.update(plaintext, 'utf8'), cipher.final()])
  const tag = cipher.getAuthTag()
  return [CIPHERTEXT_VERSION, iv.toString('base64url'), tag.toString('base64url'), ciphertext.toString('base64url')].join('.')
}

/** Throws when the value was not produced by {@link encryptField} with the same purpose and context. */
export function decryptField(encrypted: string, purpose: FieldKeyPurpose, associatedData: string): string {
  const parts = encrypted.split('.')
  if (parts.length !== 4 || parts[0] !== CIPHERTEXT_VERSION) {
    throw new Error('Unsupported encrypted field format.')
  }
  const [, iv, tag, ciphertext] = parts as [string, string, string, string]
  const decipher = createDecipheriv('aes-256-gcm', derivedKey(purpose), Buffer.from(iv, 'base64url'))
  decipher.setAAD(Buffer.from(associatedData, 'utf8'))
  decipher.setAuthTag(Buffer.from(tag, 'base64url'))
  return Buffer.concat([decipher.update(Buffer.from(ciphertext, 'base64url')), decipher.final()]).toString('utf8')
}

/**
 * Keyed one-way digest (HMAC-SHA-256, base64url) for values that only ever need to be compared,
 * such as backup codes. Keyed so a leaked table cannot be brute-forced offline without the key.
 */
export function keyedDigest(value: string, purpose: FieldKeyPurpose): string {
  return createHmac('sha256', derivedKey(purpose)).update(value, 'utf8').digest('base64url')
}
