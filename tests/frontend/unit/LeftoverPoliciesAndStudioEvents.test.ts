import { describe, it, expect, vi, beforeEach } from 'vitest'
import { existsSync } from 'node:fs'
import { resolve } from 'node:path'

const state = vi.hoisted(() => ({ user: null as any }))
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => (state.user ? { user: state.user, session: { token: 't' } } : null)) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import infraEvaluate from '~~/server/api/infra/alerts/evaluate.post'
import templatesPost from '~~/server/api/tickets/templates.post'
import templatesPut from '~~/server/api/tickets/templates.put'
import { toStudioEvent, studioEventsProviderFor } from '~~/server/utils/studioEventsProvider'

const web = (p: string) => resolve(__dirname, '../../../src/frontend/web', p)

function as(role: string, body: unknown) {
  state.user = { id: 'u-1', name: 'U', email: 'u@x', role }
  const headers = { cookie: 'better-auth.session_token=t.sig' }
  return { method: 'POST', context: {}, headers: new Headers(headers), node: { req: { method: 'POST', url: '/api/x', headers }, res: {} }, path: '/api/x', _requestBody: JSON.stringify(body) } as any
}

beforeEach(() => { state.user = null; delete process.env.HEIMDALL_ENABLE_DEV; delete process.env.VITEST; process.env.NODE_ENV = 'development' })

describe('routes that needed only a session', () => {
  it('raises infrastructure tickets for endpoint configurators only; clearing the dedup window is system administration', async () => {
    await expect(infraEvaluate(as('technician', { alertType: 'DiskSpaceLow', hostname: 'IPC-1' }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(infraEvaluate(as('engineer', { alertType: 'DiskSpaceLow', clearDedupWindow: true }))).rejects.toMatchObject({ statusCode: 403 })
    await expect(infraEvaluate(as('system_admin', { alertType: 'DiskSpaceLow', clearDedupWindow: true }))).resolves.toMatchObject({ success: true })
  })

  it('writes error templates only with FunctionalSettingsManagement', async () => {
    const tmpl = { errorCode: 'E-X-1', shortDescription: 'x', category: 'Error' }
    await expect(templatesPost(as('technician', tmpl))).rejects.toMatchObject({ statusCode: 403 })
    await expect(templatesPut(as('operator', tmpl))).rejects.toMatchObject({ statusCode: 403 })
  })
})

describe('removed leftovers', () => {
  it('has no auto-assign setting and no caller-less BFF routes any more', () => {
    for (const p of [
      'server/api/tickets/settings.get.ts', 'server/api/tickets/settings.post.ts', 'server/api/analytics/kpis.get.ts',
      'server/api/components', 'server/api/delegations', 'server/api/skills/user.get.ts', 'server/api/tickets/templates/export-tcdut.get.ts',
      'server/api/inventory/tags.get.ts', 'server/api/inventory/spare-parts/report.get.ts', 'server/api/pki/validate-endpoint.post.ts',
      'server/api/integrations/copia/commit-runtime.post.ts', 'server/api/integrations/copia/extract-config.post.ts',
      'server/api/integrations/copia/notify-pending.post.ts', 'server/api/v1/automation/security-groups/sync.post.ts'
    ]) expect(existsSync(web(p)), p).toBe(false)
    expect(existsSync(web('server/api/v1/automation/security-groups/docs.get.ts'))).toBe(true)
  })
})

describe('Better-Auth Studio event adapter', () => {
  const event = (type: string) => ({ id: 'e', type, timestamp: new Date(), status: 'success' as const, userId: 'u', source: 'app' as const, display: { message: `msg ${type}`, severity: 'warning' as const } })

  it('passes Studio types, maps Heimdall MFA types and drops unknown ones', () => {
    expect(toStudioEvent(event('session.created'))?.type).toBe('session.created')
    expect(toStudioEvent(event('mfa.disabled'))).toMatchObject({ type: 'user.updated', metadata: { heimdallEventType: 'mfa.disabled' }, display: { message: 'msg mfa.disabled', severity: 'warning' } })
    expect(toStudioEvent(event('mfa.backup_code_used'))?.type).toBe('user.logged_in')
    expect(toStudioEvent(event('test.event'))).toBeNull()
  })

  it('stores every event unchanged and only reshapes what Studio reads', async () => {
    const ingested: any[] = []
    const base: any = {
      ingest: async (e: any) => { ingested.push(e) },
      ingestBatch: async () => {},
      query: async () => ({ events: [event('mfa.enabled'), event('custom.thing'), event('user.joined')], hasMore: false, nextCursor: null }),
      count: async () => 3,
      healthCheck: async () => true
    }
    const studio = studioEventsProviderFor(base)
    await studio.ingest(event('user.logged_in') as any)
    expect(ingested[0].type).toBe('user.logged_in')
    const res = await studio.query!({ limit: 10 })
    expect(res.events.map(e => e.type)).toEqual(['user.updated', 'user.joined'])
  })
})
