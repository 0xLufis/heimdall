import { afterEach, describe, expect, it, vi } from 'vitest'
import { useAuthSession } from '~/composables/useAuthSession'
import {
  actsAsItAdmin,
  DEFAULT_ADMIN_ROLE_DELEGATION,
  mayAdministerUsers,
  normalizeAdminRoleDelegation
} from '~/utils/adminRoleDelegation'
import { fetchAdminRoleDelegation } from '~~/server/utils/adminRoleDelegation'
import { evaluateUserAdministrationDelegation } from '~~/server/utils/adminGuard'

/**
 * Admin Role Delegation: the UI defaulted both switches to "on" while the backend applied the
 * pseudo-IT-admin delegation only when stored as true, and `allowEngineeringAdminUserCreation` was
 * enforced nowhere. UI, settings page and BFF now read one normalized value, off by default.
 */
const ON = { heimdallAdminIsPseudoItAdmin: true, allowEngineeringAdminUserCreation: true }

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('one delegation value, off by default', () => {
  it('is off unless a switch is exactly true', () => {
    expect(DEFAULT_ADMIN_ROLE_DELEGATION).toEqual({ heimdallAdminIsPseudoItAdmin: false, allowEngineeringAdminUserCreation: false })
    expect(normalizeAdminRoleDelegation(undefined)).toEqual(DEFAULT_ADMIN_ROLE_DELEGATION)
    expect(normalizeAdminRoleDelegation({ heimdallAdminIsPseudoItAdmin: 'true', allowEngineeringAdminUserCreation: 1 })).toEqual(DEFAULT_ADMIN_ROLE_DELEGATION)
    expect(normalizeAdminRoleDelegation(ON)).toEqual(ON)
  })

  it('starts the UI with the delegation off', () => {
    const session = useAuthSession()
    expect(session.adminRoleDelegation.value).toEqual(DEFAULT_ADMIN_ROLE_DELEGATION)
    session.setSimulatedPersona({ id: 'p', name: 'P', email: 'p@factory.test', role: 'heimdall_admin' } as any)
    expect(session.isItAdmin.value).toBe(false)
    session.setSimulatedPersona({ id: 'e', name: 'E', email: 'e@factory.test', role: 'engineering_admin' } as any)
    expect(session.canManageUsers.value).toBe(false)
    session.setAdminRoleDelegation(ON)
    expect(session.canManageUsers.value).toBe(true)
    session.setAdminRoleDelegation(DEFAULT_ADMIN_ROLE_DELEGATION)
    session.clearSimulatedPersona()
  })

  it('derives the flags from the switches', () => {
    expect(actsAsItAdmin('heimdall_admin', DEFAULT_ADMIN_ROLE_DELEGATION)).toBe(false)
    expect(actsAsItAdmin('heimdall_admin', ON)).toBe(true)
    expect(actsAsItAdmin('engineering_admin', ON)).toBe(false)
    expect(actsAsItAdmin('it_admin', DEFAULT_ADMIN_ROLE_DELEGATION)).toBe(true)
    expect(mayAdministerUsers('engineering_admin', DEFAULT_ADMIN_ROLE_DELEGATION)).toBe(false)
    expect(mayAdministerUsers('engineering_admin', ON)).toBe(true)
    expect(mayAdministerUsers('heimdall_admin', DEFAULT_ADMIN_ROLE_DELEGATION)).toBe(true)
    expect(mayAdministerUsers('it_admin', ON)).toBe(false)
  })
})

describe('BFF enforcement of allowEngineeringAdminUserCreation', () => {
  it('refuses engineering administrators on admin endpoints while off', () => {
    for (const path of ['/admin/create-user', '/admin/set-role', '/admin/ban-user', '/admin/set-user-password', '/admin/list-user-sessions']) {
      expect(evaluateUserAdministrationDelegation(path, 'engineering_admin', DEFAULT_ADMIN_ROLE_DELEGATION), path).toMatch(/switched off/)
      expect(evaluateUserAdministrationDelegation(path, 'engineering_admin', ON), path).toBeNull()
      expect(evaluateUserAdministrationDelegation(path, 'heimdall_admin', DEFAULT_ADMIN_ROLE_DELEGATION), path).toBeNull()
    }
    expect(evaluateUserAdministrationDelegation('/admin/list-users', 'engineering_admin', DEFAULT_ADMIN_ROLE_DELEGATION)).toBeNull()
  })

  it('reads the backend as the caller and fails closed', async () => {
    const fetchMock = vi.fn(async () => new Response(JSON.stringify(ON), { status: 200 }))
    vi.stubGlobal('fetch', fetchMock)
    // No credentials: no call at all (the dev backend would answer as an administrator)
    const OFF = { ...DEFAULT_ADMIN_ROLE_DELEGATION, pseudoItAdminAppliesToCaller: false, userCreationAppliesToCaller: false }
    expect(await fetchAdminRoleDelegation({})).toEqual(OFF)
    expect(fetchMock).not.toHaveBeenCalled()

    // The effective read (any signed-in user), with whether each switch applies to the caller.
    fetchMock.mockImplementationOnce(async () => new Response(JSON.stringify({ ...ON, userCreationAppliesToCaller: true }), { status: 200 }))
    expect(await fetchAdminRoleDelegation({ Authorization: 'Bearer t' })).toEqual({ ...ON, pseudoItAdminAppliesToCaller: false, userCreationAppliesToCaller: true })
    expect(String((fetchMock.mock.calls[0] as any)[0])).toMatch(/\/api\/v1\/systemsettings\/admin-role-delegation\/effective$/)
    expect(new Headers((fetchMock.mock.calls[0] as any)[1].headers).get('authorization')).toBe('Bearer t')

    fetchMock.mockImplementationOnce(async () => new Response('forbidden', { status: 403 }))
    expect(await fetchAdminRoleDelegation({ Authorization: 'Bearer t' })).toEqual(OFF)
    fetchMock.mockImplementationOnce(async () => { throw new Error('backend down') })
    expect(await fetchAdminRoleDelegation({ Authorization: 'Bearer t' })).toEqual(OFF)
  })
})
