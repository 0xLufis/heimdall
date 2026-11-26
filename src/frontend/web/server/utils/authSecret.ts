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

const LOOPBACK_HOSTS = new Set(['localhost', '127.0.0.1', '[::1]', '::1', '0.0.0.0'])

/**
 * Why `url` cannot be the production `BETTER_AUTH_URL`, or `null` when it can (security review r9 S1). Better-Auth
 * derives everything origin-bound from it: the trusted origins of its CSRF check (a sign-in from any other origin is
 * refused `INVALID_ORIGIN`), the `__Secure-` prefix and `Secure` flag of the session cookie (only with an https URL)
 * and the redirect URIs of SSO. Unset, it fell back to `http://localhost:3000`, which a real deployment never is.
 */
/**
 * Plain `http:` origins in production only with `HEIMDALL_ALLOW_HTTP_ORIGIN=true` (security review r10 B-8): over
 * http the session cookie has no `Secure` flag and no `__Secure-` prefix and travels in clear text. The switch is
 * for an isolated plant network without TLS, by an explicit operator decision.
 */
export function httpOriginAllowed(env: Record<string, string | undefined> = process.env): boolean {
  return env.HEIMDALL_ALLOW_HTTP_ORIGIN === 'true'
}

export function productionAuthUrlProblem(url: string | undefined | null, allowHttp = httpOriginAllowed()): string | null {
  const value = (url ?? '').trim()
  if (value === '') return 'BETTER_AUTH_URL is not set'
  let parsed: URL
  try {
    parsed = new URL(value)
  } catch {
    return 'BETTER_AUTH_URL is not an absolute URL'
  }
  if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') return 'BETTER_AUTH_URL must be an http(s) URL'
  const host = parsed.hostname.toLowerCase()
  if (isLoopbackHost(host)) {
    return 'BETTER_AUTH_URL names this machine (localhost); set the public origin users open'
  }
  if (parsed.protocol === 'http:' && !allowHttp) {
    return 'BETTER_AUTH_URL is plain http (no Secure session cookie); use https, or set HEIMDALL_ALLOW_HTTP_ORIGIN=true for an isolated network without TLS'
  }
  return null
}

function isLoopbackHost(host: string): boolean {
  return LOOPBACK_HOSTS.has(host) || host.endsWith('.localhost') || host.startsWith('127.')
    || host.startsWith('[::ffff:127.') || host.startsWith('[::ffff:7f')
}

/**
 * Why `BETTER_AUTH_TRUSTED_ORIGINS` (read by Better-Auth itself, comma-separated) cannot be used in production, or
 * `null` (security review r10 B-8): every entry must be one absolute http(s) origin. Better-Auth accepts wildcard
 * patterns there (`*`, `https://*.example.com`), which would trust sign-in requests from any matching site.
 */
export function productionTrustedOriginsProblem(value: string | undefined | null, allowHttp = httpOriginAllowed()): string | null {
  const entries = (value ?? '').split(',').map(e => e.trim()).filter(Boolean)
  for (const entry of entries) {
    if (entry.includes('*') || entry.includes('?')) return `BETTER_AUTH_TRUSTED_ORIGINS entry '${entry.slice(0, 100)}' is a pattern; list exact origins`
    let parsed: URL
    try {
      parsed = new URL(entry)
    } catch {
      return `BETTER_AUTH_TRUSTED_ORIGINS entry '${entry.slice(0, 100)}' is not an absolute URL`
    }
    if (parsed.protocol !== 'https:' && parsed.protocol !== 'http:') return `BETTER_AUTH_TRUSTED_ORIGINS entry '${entry.slice(0, 100)}' is not an http(s) origin`
    if (parsed.protocol === 'http:' && !allowHttp) return `BETTER_AUTH_TRUSTED_ORIGINS entry '${entry.slice(0, 100)}' is plain http; use https or set HEIMDALL_ALLOW_HTTP_ORIGIN=true`
  }
  return null
}
