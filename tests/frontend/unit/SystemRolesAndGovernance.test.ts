import { describe, it, expect } from 'vitest'
import { DEMO_PERSONAS } from '../../../src/frontend/web/app/composables/useAuthSession'

describe('System Role Expansion & Governance Taxonomy Suite', () => {
  it('defines the 4 specialized system admin personas and separates engineering admin from line management', () => {
    const roles = DEMO_PERSONAS.map(p => p.role)

    // 1. System Admin (God user)
    const sysAdmin = DEMO_PERSONAS.find(p => p.role === 'system_admin')
    expect(sysAdmin).toBeDefined()
    expect(sysAdmin?.description).toContain('Superuser')

    // 2. Heimdall Admin
    const heimdallAdmin = DEMO_PERSONAS.find(p => p.role === 'heimdall_admin')
    expect(heimdallAdmin).toBeDefined()
    expect(heimdallAdmin?.description).toContain('Platform Admin')

    // 3. IT Admin
    const itAdmin = DEMO_PERSONAS.find(p => p.role === 'it_admin')
    expect(itAdmin).toBeDefined()
    expect(itAdmin?.description).toContain('IT Admin')

    // 4. Engineering Admin
    const engAdmin = DEMO_PERSONAS.find(p => p.role === 'engineering_admin')
    expect(engAdmin).toBeDefined()
    expect(engAdmin?.description).toContain('Engineering Admin')

    // Line Management (manager) is distinct from engineering admin
    const plantManager = DEMO_PERSONAS.find(p => p.role === 'manager')
    expect(plantManager).toBeDefined()
    expect(plantManager?.description).toContain('Line Management')
    expect(engAdmin?.role).not.toBe(plantManager?.role)
  })

})
