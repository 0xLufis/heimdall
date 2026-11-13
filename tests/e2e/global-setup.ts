import { mkdirSync, writeFileSync } from 'node:fs'
import { dirname } from 'node:path'
import { request, type FullConfig } from '@playwright/test'
import { E2E_STORAGE_STATE, buildStorageState, type StoredCookie } from './support/e2eSession'

/**
 * Signs in once per e2e run through the development SSO simulation and stores the session for every
 * spec (see support/e2eSession.ts). Never fails the run: without the simulation (403, dev features
 * off) or a reachable stack the state carries only the dev bypass cookie.
 */
export default async function globalSetup(config: FullConfig) {
  const baseURL = String(config.projects[0]?.use?.baseURL || process.env.E2E_BASE_URL || 'http://localhost:3000').replace(/\/+$/, '')
  const email = process.env.E2E_SSO_EMAIL || 'admin@heimdall.dev'
  let cookies: StoredCookie[] = []

  const api = await request.newContext({ baseURL })
  try {
    const res = await api.post('/api/auth/sso/simulate', { data: { email }, timeout: 60_000 })
    if (res.ok()) {
      cookies = (await api.storageState()).cookies as StoredCookie[]
      console.log(`[e2e] signed in as ${email} through the SSO simulation`)
    } else {
      console.warn(`[e2e] SSO simulation answered ${res.status()}: specs needing a real session will skip (enable dev features or set E2E_STORAGE_STATE)`)
    }
  } catch (err) {
    console.warn(`[e2e] SSO simulation unreachable at ${baseURL}: ${(err as Error).message}`)
  } finally {
    await api.dispose()
  }

  mkdirSync(dirname(E2E_STORAGE_STATE), { recursive: true })
  writeFileSync(E2E_STORAGE_STATE, JSON.stringify(buildStorageState(cookies, baseURL), null, 2))
}
