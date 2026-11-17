// @vitest-environment node
import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// The generic proxy gates module endpoints on the backend path it forwards (review remote-14): the app calls
// `/api/proxy/inventory/...` and `/api/proxy/MaintenanceTicket/...` without `v1/`, which the old
// `/proxy/v1/<module>` match in the middleware let through with the module off.
const proxied = vi.hoisted(() => [] as string[])
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => null) } } }))
vi.mock('~~/server/utils/backendProxy', async (original) => ({
  ...(await original() as object),
  proxyToBackend: vi.fn(async (_event: unknown, _prefix: string, subPath: string) => { proxied.push(subPath); return { ok: true } })
}))

import { moduleOfBackendPath } from '~~/server/utils/featureFlags'

const ORIGINAL_ENV = { ...process.env }
let proxyRoute: (event: any) => Promise<unknown>

beforeEach(async () => {
  proxied.length = 0
  vi.stubGlobal('defineEventHandler', (handler: unknown) => handler)
  proxyRoute = (await import('~~/server/api/proxy/[...path]')).default as any
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

const call = async (path: string) => proxyRoute({ context: { params: { path } } })

describe('module gating of the generic proxy', () => {
  it('maps backend controllers to their module, decoded and case-insensitive', () => {
    expect(moduleOfBackendPath('inventory/registry')).toBe('inventory')
    expect(moduleOfBackendPath('Inventory/abc')).toBe('inventory')
    expect(moduleOfBackendPath('%69nventory/x')).toBe('inventory')
    expect(moduleOfBackendPath('MaintenanceTicket/42')).toBe('ticketing')
    expect(moduleOfBackendPath('tickets/42/attachments')).toBe('ticketing')
    expect(moduleOfBackendPath('Delegation/bindings')).toBe('ticketing')
    expect(moduleOfBackendPath('Component/assign-part')).toBe('inventory')
    expect(moduleOfBackendPath('Analytics/trends')).toBe('telemetry')
    expect(moduleOfBackendPath('DiagnosticSnapshot/1')).toBe('telemetry')
    expect(moduleOfBackendPath('Machine/1')).toBeNull()
    expect(moduleOfBackendPath('ClientPc/1/remote-access')).toBeNull()
    expect(moduleOfBackendPath('')).toBeNull()
  })

  it('answers 503 for a disabled module with or without v1/, and forwards everything else', async () => {
    process.env.HEIMDALL_MODULE_PRESET = 'telemetry-only'
    for (const path of ['inventory/registry', 'v1/inventory/registry', 'Inventory/x', 'MaintenanceTicket/42', 'v1/MaintenanceTicket/42', 'Delegation', 'Component/assign-part', 'parts-catalogue/suppliers']) {
      await expect(call(path), path).rejects.toMatchObject({ statusCode: 503 })
    }
    expect(proxied).toEqual([])
    await expect(call('Analytics/trends')).resolves.toEqual({ ok: true })
    await expect(call('Machine/1')).resolves.toEqual({ ok: true })
    await expect(call('ClientPc/1/remote-access')).resolves.toEqual({ ok: true })
    expect(proxied).toEqual(['Analytics/trends', 'Machine/1', 'ClientPc/1/remote-access'])

    process.env.HEIMDALL_MODULE_PRESET = 'all'
    await expect(call('inventory/registry')).resolves.toEqual({ ok: true })
  })
})
