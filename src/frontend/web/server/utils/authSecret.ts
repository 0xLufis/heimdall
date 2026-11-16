/**
 * `BETTER_AUTH_SECRET` values that are published in this repository (compose defaults, `.env` examples).
 * Anyone can read them, so a production BFF must never run with one: the secret signs session cookies and
 * keys Identity Studio's session cookie (`studioHandler.ts`), which could then be forged for any user id.
 * The staging stack's own committed secret (`.env.staging`, `docker-compose.staging.yml`) is not listed:
 * staging is a test deployment that runs with `NODE_ENV=production`.
 */
export const PUBLISHED_AUTH_SECRETS: readonly string[] = [
  'heimdall-default-dev-secret-key-32-chars-min-security',
  'heimdall-dev-secret-key-32-chars-min-security',
  // Former default of docker-compose.prod.yml (the variable is required there now).
  'heimdall_prod_auth_secret_minimum_32_characters_long',
  // src/frontend/web/.env.example
  'heimdall_super_secret_plant_key_2026'
]

/** Why `secret` must not be used in production, or `null` when it is acceptable. */
export function productionAuthSecretProblem(secret: string | undefined | null): string | null {
  const value = (secret ?? '').trim()
  if (value === '') return 'BETTER_AUTH_SECRET is not set'
  if (PUBLISHED_AUTH_SECRETS.includes(value)) return 'BETTER_AUTH_SECRET is a default published in the Heimdall repository'
  return null
}
