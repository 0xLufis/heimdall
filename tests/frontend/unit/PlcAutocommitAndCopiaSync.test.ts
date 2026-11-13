import { describe, it, expect, beforeEach } from 'vitest'
import { setUserCopiaKey, clearUserCopiaKey } from '../../../src/frontend/web/server/utils/copiaUserKeyStore'

// The PLC extraction, controller branch and pending-sync pipeline lives in the backend
// (/api/v1/copia/...); the BFF only keeps each engineer's personal Copia key.
describe('Copia personal keys (anti user-pooling)', () => {
  beforeEach(() => clearUserCopiaKey('usr-eng-001'))

  it('rejects generic service account keys in compliance with Copia ToS', () => {
    expect(() => setUserCopiaKey('usr-eng-001', 'service-user')).toThrow(/EULA Compliance Violation/)
    expect(() => setUserCopiaKey('usr-eng-001', 'heimdall-probe')).toThrow(/EULA Compliance Violation/)
    expect(() => setUserCopiaKey('usr-eng-001', 'shared-automation-key')).toThrow(/EULA Compliance Violation/)
  })

  it('accepts a personal token', () => {
    expect(() => setUserCopiaKey('usr-eng-001', 'copia_pat_valid_personal_token_9918')).not.toThrow()
  })
})
