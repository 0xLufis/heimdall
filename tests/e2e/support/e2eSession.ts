import { existsSync, readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/**
 * How the e2e suites get a signed-in session (no hard-coded `better-auth.session_token`: a pasted
 * token expires with its database row and then silently tests the login redirect instead).
 *
 * `global-setup.ts` signs in once per run through the development SSO simulation
 * (`POST /api/auth/sso/simulate`, dev features on; a real Better-Auth session with the signed cookie)
 * as `E2E_SSO_EMAIL` (default the seeded `admin@heimdall.dev`) and stores the browser state at
 * {@link E2E_STORAGE_STATE}. Every spec starts from that state (playwright.config.ts) together with
 * the dev bypass cookie. When the simulation is off (403) the state holds only the bypass cookie and
 * specs that need a real session skip (`realSessionCookie() === null`).
 */

export interface StoredCookie {
  name: string
  value: string
  domain: string
  path: string
  expires: number
  httpOnly: boolean
  secure: boolean
  sameSite: 'Strict' | 'Lax' | 'None'
}

export interface StorageState {
  cookies: StoredCookie[]
  origins: Array<{ origin: string; localStorage: Array<{ name: string; value: string }> }>
}

export const SESSION_COOKIE = 'better-auth.session_token'
export const DEV_BYPASS_COOKIE = 'heimdall_test_session'

/** Where global-setup writes the state (`E2E_STORAGE_STATE` overrides; under Playwright's output folder by default). */
export const E2E_STORAGE_STATE = process.env.E2E_STORAGE_STATE
  || resolve(process.env.E2E_OUTPUT_DIR || resolve(__dirname, '../../../src/frontend/web/test-results/e2e'), '.auth/session.json')

/** The dev auth bypass cookie for `baseURL`'s host. */
export function devBypassCookie(baseURL: string): StoredCookie {
  return { name: DEV_BYPASS_COOKIE, value: 'true', domain: new URL(baseURL).hostname, path: '/', expires: -1, httpOnly: false, secure: false, sameSite: 'Lax' }
}

/** The state the specs start from: the session cookies (if any) plus the dev bypass cookie, never twice. */
export function buildStorageState(sessionCookies: StoredCookie[], baseURL: string): StorageState {
  const cookies = sessionCookies.filter(c => c.name !== DEV_BYPASS_COOKIE)
  return { cookies: [...cookies, devBypassCookie(baseURL)], origins: [] }
}

/** The real Better-Auth session cookie stored by global-setup, or null (simulation off / no setup run). */
export function realSessionCookie(path = E2E_STORAGE_STATE): StoredCookie | null {
  if (!existsSync(path)) return null
  try {
    const state = JSON.parse(readFileSync(path, 'utf8')) as StorageState
    return state.cookies.find(c => c.name === SESSION_COOKIE || c.name === `__Secure-${SESSION_COOKIE}`) ?? null
  } catch {
    return null
  }
}
