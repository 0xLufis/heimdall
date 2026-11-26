/**
 * `BETTER_AUTH_SECRET` values that were ever committed to this repository (compose defaults, `.env` files).
 * Git history keeps them, so a production BFF must never run with one: the secret signs session cookies and
 * keys Identity Studio's session cookie (`studioHandler.ts`), which could then be forged for any user id.
 * The backend keeps the matching lists for the agent and encryption keys (`Heimdall.Contracts`
 * `PublishedSecrets`); add every value committed in future to both (security review r9 S2).
 */
export const PUBLISHED_AUTH_SECRETS: readonly string[] = [
  'heimdall-default-dev-secret-key-32-chars-min-security',
  'heimdall-dev-secret-key-32-chars-min-security',
  // Former default of docker-compose.prod.yml (the variable is required there now).
  'heimdall_prod_auth_secret_minimum_32_characters_long',
  // src/frontend/web/.env.example
  'heimdall_super_secret_plant_key_2026',
  // .env.staging and docker-compose.staging.yml until 2026-11-26 (security review r9 S2): staging runs with
  // NODE_ENV=production, so a staging deployment that used it no longer starts until it is rotated.
  'heimdall_staging_auth_secret_minimum_32_characters_long!'
]

/** `HEIMDALL_ENCRYPTION_KEY` values that were ever committed (the backend's `PublishedSecrets.EncryptionKeys`). */
export const PUBLISHED_ENCRYPTION_KEYS: readonly string[] = [
  'Heimdall_AES256_GCM_DevSecretKey_32B',
  'Heimdall_AES256_GCM_Staging_Key_2026_Secure32B!'
]

/** Why `secret` must not be used in production, or `null` when it is acceptable. */
export function productionAuthSecretProblem(secret: string | undefined | null): string | null {
  const value = (secret ?? '').trim()
  if (value === '') return 'BETTER_AUTH_SECRET is not set'
  if (PUBLISHED_AUTH_SECRETS.includes(value)) return 'BETTER_AUTH_SECRET is a default published in the Heimdall repository'
  return null
}
