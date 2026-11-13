import { describe, it, expect } from 'vitest'
import { mkdtempSync, writeFileSync, readFileSync, readdirSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { buildStorageState, devBypassCookie, realSessionCookie, SESSION_COOKIE, type StoredCookie } from '../../e2e/support/e2eSession'

// The e2e suites get their session from global-setup (dev SSO simulation), never a pasted token.
const session: StoredCookie = { name: SESSION_COOKIE, value: 'tok.sig', domain: 'localhost', path: '/', expires: -1, httpOnly: true, secure: false, sameSite: 'Lax' }

describe('e2e session setup', () => {
  it('stores the simulated session plus the dev bypass cookie, once', () => {
    const state = buildStorageState([session, devBypassCookie('http://localhost:3000')], 'http://localhost:3000')
    expect(state.cookies.map(c => c.name)).toEqual([SESSION_COOKIE, 'heimdall_test_session'])
    expect(buildStorageState([], 'http://127.0.0.1:3000').cookies).toEqual([devBypassCookie('http://127.0.0.1:3000')])
    expect(devBypassCookie('http://127.0.0.1:3000').domain).toBe('127.0.0.1')
  })

  it('reads the real session back, or null without one', () => {
    const dir = mkdtempSync(join(tmpdir(), 'e2e-state-'))
    const file = join(dir, 'session.json')
    expect(realSessionCookie(file)).toBeNull()
    writeFileSync(file, JSON.stringify(buildStorageState([session], 'http://localhost:3000')))
    expect(realSessionCookie(file)?.value).toBe('tok.sig')
    writeFileSync(file, JSON.stringify(buildStorageState([], 'http://localhost:3000')))
    expect(realSessionCookie(file)).toBeNull()
  })

  it('no spec hard-codes a Better-Auth session token any more', () => {
    const dir = resolve(__dirname, '../../e2e')
    for (const f of readdirSync(dir).filter(n => n.endsWith('.spec.ts'))) {
      expect(readFileSync(join(dir, f), 'utf8'), f).not.toMatch(/better-auth\.session_token['"],\s*value:/)
    }
    const config = readFileSync(resolve(__dirname, '../../../src/frontend/web/playwright.config.ts'), 'utf8')
    expect(config).toContain("globalSetup: '../../../tests/e2e/global-setup.ts'")
    expect(config).toContain('storageState: E2E_STORAGE_STATE')
  })
})
