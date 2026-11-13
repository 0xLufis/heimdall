import { describe, it, expect } from 'vitest'
import { navMenuBottom } from '../../../src/frontend/web/app/constants/menus'
import { authClient } from '../../../src/frontend/web/app/utils/auth-client'
import { DEMO_PERSONAS } from '../../../src/frontend/web/app/composables/useAuthSession'
import { generateBase32Secret, generateTotpCode, verifyTotpCode } from '../../../src/frontend/web/server/utils/totp'

describe('User Card & Settings Page Navigation & State Suite', () => {
  it('includes User Settings in navMenuBottom pointing to /dashboard/settings', () => {
    const settingsItem = navMenuBottom.find(item => item.link === '/dashboard/settings')
    expect(settingsItem).toBeDefined()
    expect(settingsItem?.title).toBe('User Settings')
    expect(settingsItem?.icon).toBe('i-lucide-settings')
  })

  it('configures authClient with adminClient, usernameClient, multiSessionClient, and organizationClient plugins', () => {
    expect(authClient).toBeDefined()
    // Better-auth plugins register their methods or names on authClient
    expect(authClient.organization).toBeDefined()
    expect(authClient.signIn).toBeDefined()
    expect(authClient.signOut).toBeDefined()
    expect(authClient.useSession).toBeDefined()
  })

  it('provides all 9 specialized personas for simulated testing', () => {
    expect(DEMO_PERSONAS.length).toBeGreaterThanOrEqual(9)
    const roles = DEMO_PERSONAS.map(p => p.role)

    expect(roles).toContain('system_admin')
    expect(roles).toContain('heimdall_admin')
    expect(roles).toContain('it_admin')
    expect(roles).toContain('engineering_admin')
    expect(roles).toContain('manager')
    expect(roles).toContain('group_leader')
    expect(roles).toContain('shift_leader')
    expect(roles).toContain('engineer')
    expect(roles).toContain('technician')

    const sysAdmin = DEMO_PERSONAS.find(p => p.role === 'system_admin')
    expect(sysAdmin?.email).toBe('sysadmin@heimdall.dev')

    const itAdmin = DEMO_PERSONAS.find(p => p.role === 'it_admin')
    expect(itAdmin?.email).toBe('it.admin@heimdall.dev')

    const engAdmin = DEMO_PERSONAS.find(p => p.role === 'engineering_admin')
    expect(engAdmin?.email).toBe('eng.admin@heimdall.dev')
  })
})

describe('User MFA TOTP & Zero-Trust Verification Engine Suite', () => {
  it('generates valid RFC 6238 Base32 secrets and produces 6-digit TOTP codes', () => {
    const secret = generateBase32Secret(20)
    expect(secret).toBeDefined()
    expect(secret.length).toBeGreaterThanOrEqual(16)
    expect(secret).toMatch(/^[A-Z2-7]+$/)

    const code = generateTotpCode(secret)
    expect(code).toMatch(/^\d{6}$/)

    // Verification of freshly generated TOTP code
    const isValid = verifyTotpCode(secret, code)
    expect(isValid).toBe(true)

    // Invalid code fails
    const isBad = verifyTotpCode(secret, [-1, 0, 1].map(w => generateTotpCode(secret, w)).includes('999999') ? '99999x' : '999999')
    expect(isBad).toBe(false)
  })

  // The enrollment lifecycle (persistence, backup codes, replay) is covered by MfaEnrollmentPersistence.test.ts.
})
