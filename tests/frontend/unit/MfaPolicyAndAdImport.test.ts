import { describe, it, expect } from 'vitest'
import {
  getMfaPolicy,
  updateMfaPolicy,
  evaluateMfa,
} from '../../../src/frontend/web/server/utils/mfaPolicyStore'

describe('MFA Policy Governance & Timeout Thresholds', () => {
  it('should evaluate SysAdmin role requiring MFA on every sign-in (always)', () => {
    const res = evaluateMfa({
      role: 'SystemAdministrator',
      lastMfaAt: new Date(Date.now() - 5 * 60 * 1000).toISOString(), // 5 mins ago
    })

    expect(res.mfaRequired).toBe(true)
    expect(res.isExpired).toBe(true)
    expect(res.appliedThreshold).toBe('always')
  })

  it('should enforce weekly (7d) threshold for Engineers: valid within 7d, expired after 7d', () => {
    // Valid within 7 days (e.g. 3 days ago)
    const validRes = evaluateMfa({
      role: 'Engineer',
      lastMfaAt: new Date(Date.now() - 3 * 24 * 3600 * 1000).toISOString(),
    })
    expect(validRes.mfaRequired).toBe(false)
    expect(validRes.isExpired).toBe(false)
    expect(validRes.appliedThreshold).toBe('7d')

    // Expired after 7 days (e.g. 8 days ago)
    const expiredRes = evaluateMfa({
      role: 'Engineer',
      lastMfaAt: new Date(Date.now() - 8 * 24 * 3600 * 1000).toISOString(),
    })
    expect(expiredRes.mfaRequired).toBe(true)
    expect(expiredRes.isExpired).toBe(true)
  })

  it('should enforce monthly (30d) threshold for Technicians: valid within 30d, expired after 30d', () => {
    // Valid within 30 days (e.g. 15 days ago)
    const validRes = evaluateMfa({
      role: 'Technician',
      lastMfaAt: new Date(Date.now() - 15 * 24 * 3600 * 1000).toISOString(),
    })
    expect(validRes.mfaRequired).toBe(false)
    expect(validRes.isExpired).toBe(false)
    expect(validRes.appliedThreshold).toBe('30d')

    // Expired after 30 days (e.g. 32 days ago)
    const expiredRes = evaluateMfa({
      role: 'Technician',
      lastMfaAt: new Date(Date.now() - 32 * 24 * 3600 * 1000).toISOString(),
    })
    expect(expiredRes.mfaRequired).toBe(true)
    expect(expiredRes.isExpired).toBe(true)
  })

  it('should allow forcing MFA for ANY custom security group with custom timeout threshold', () => {
    // Add custom group rule for Quality Assurance
    const current = getMfaPolicy()
    updateMfaPolicy({
      rules: [
        ...current.rules,
        {
          id: 'rule-qa-test',
          targetType: 'group',
          targetName: 'Quality Assurance',
          forceMfa: true,
          timeoutThreshold: 'custom',
          customDays: 3,
        },
      ],
    })

    // User in QA group signed in 4 days ago (> 3 days)
    const res = evaluateMfa({
      role: 'Viewer',
      groups: ['Quality Assurance', 'Auditors'],
      lastMfaAt: new Date(Date.now() - 4 * 24 * 3600 * 1000).toISOString(),
    })

    expect(res.mfaRequired).toBe(true)
    expect(res.isExpired).toBe(true)
    expect(res.matchedRuleTarget).toBe('Quality Assurance')
  })
})

// Active Directory OU discovery, templating and import preview are backend operations
// (ActiveDirectoryController; BFF proxy: ActiveDirectoryBackendProxy.test.ts).

// PKI (root CA, OU rules, issuance) lives in the backend only since the trust-store work;
// see tests/backend/Heimdall.Backend.Tests/PkiTrustAndMappingTests.cs and MfaAndActiveDirectoryTests.
