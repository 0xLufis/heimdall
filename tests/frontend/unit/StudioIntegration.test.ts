import { beforeAll, describe, it, expect, vi } from 'vitest'

// Studio is reached with a Heimdall session of a platform administrator (security review r10 E1):
// `x-test-session: <user id>` stands in for the main app's session cookie.
vi.mock('~~/server/utils/requestSession', () => ({
  requestSession: async (event: any) => {
    const headers = event?.node?.req?.headers ?? event?.headers ?? {}
    const id = headers['x-test-session']
    return id ? { session: { token: `t-${id}` }, user: { id } } : null
  }
}))
import { TEST_DATABASE_STARTUP_TIMEOUT_MS, useTestDatabase } from '~~/vitest.database'
import studioConfig from '~/../studio.config'
import catchAllHandler from '~/../server/routes/admin/studio/[...all]'
import { handleStudioEvent } from '~/../server/utils/studioHandler'
import indexHandler from '~/../server/routes/admin/studio/index'
import { navMenu } from '~/constants/menus'
import { authEvents, hbSchema } from '~/../server/database/drizzle/schema'
import { useDb } from '~/../server/utils/db'
import * as authSchema from '~/../server/database/drizzle/schema'
import { createDrizzleEventsProvider } from '~/../server/utils/studioEventsProvider'

// Two one-off start-up costs land in this file: the in-memory test database (PGlite + migrations,
// used by the events provider) and Better-Auth Studio's API router, which Studio imports on the
// first /api request. Both are paid in beforeAll with the start-up timeout instead of inside a
// test's 5 s budget, where they used to time out under parallel load.
useTestDatabase()

const ADMIN_HEADERS = { 'x-test-session': 'studio-root' }

function studioRequest(url: string, headers: Record<string, string> = ADMIN_HEADERS): any {
  const all = { host: 'localhost:3000', accept: 'application/json', ...headers }
  return {
    method: 'GET',
    path: url,
    headers: all,
    node: { req: { url, headers: all, socket: { encrypted: false } } },
  }
}

beforeAll(async () => {
  await useDb().insert(authSchema.user).values({ id: 'studio-root', name: 'Root', email: 'studio-root@factory.test', role: 'system_admin' })
  await catchAllHandler(studioRequest('/admin/studio/api/health'))
}, TEST_DATABASE_STARTUP_TIMEOUT_MS)

describe('Better Auth Studio Integration (/admin/studio)', () => {
  it('has correct Studio configuration settings', () => {
    expect(studioConfig.basePath).toBe('/admin/studio')
    expect(studioConfig.metadata?.title).toBe('Heimdall Identity Studio')
    expect(studioConfig.metadata?.theme).toBe('dark')
    expect(studioConfig.access?.roles).toContain('system_admin')
    expect(studioConfig.access?.roles).toContain('heimdall_admin')
    expect(studioConfig.access?.roles).toContain('admin')
    // A platform tool: tenant IT administrators are not admitted (security review r10 E1).
    expect(studioConfig.access?.roles).not.toContain('it_admin')
    expect(studioConfig.events?.enabled).toBe(true)
    expect(studioConfig.events?.tableName).toBe('auth_events')
    expect(studioConfig.events?.schema).toBe('auth')
    expect(studioConfig.events?.clientType).toBe('drizzle')
    expect(studioConfig.events?.liveMarquee?.enabled).toBe(true)
    expect(studioConfig.events?.provider).toBeDefined()
  })

  it('exposes Identity Studio in the Administration sidebar navigation menu with external blank target', () => {
    const settingsSection = navMenu.find((group) => group.heading === 'Administration')
    expect(settingsSection).toBeDefined()
    const studioItem: any = settingsSection?.items.find((item: any) => item.link === '/admin/studio')
    expect(studioItem).toBeDefined()
    expect(studioItem?.title).toBe('Identity Studio')
    expect(studioItem?.icon).toBe('i-lucide-fingerprint')
    expect(studioItem?.external).toBe(true)
    expect(studioItem?.target).toBe('_blank')
  })

  it('defines authEvents table in Drizzle schema under the auth schema', () => {
    expect(authEvents).toBeDefined()
    expect(hbSchema.schemaName).toBe('auth')
  })

  it('serves Studio SPA on GET /admin/studio via index handler with rewritten asset paths', async () => {
    const mockEvent: any = {
      method: 'GET',
      headers: {
        host: 'localhost:3000',
        ...ADMIN_HEADERS,
      },
      node: {
        req: {
          headers: { host: 'localhost:3000', ...ADMIN_HEADERS },
          url: '/admin/studio',
          socket: { encrypted: false },
        },
      },
    }

    const response = await indexHandler(mockEvent)
    expect(response.status).toBe(200)
    expect(response.headers.get('content-type')).toContain('text/html')

    const html = await response.text()
    expect(html).toContain('/admin/studio/assets/')
    expect(html).toContain('Heimdall Identity Studio')
    expect(html).toContain('"basePath":"/admin/studio"')
  })

  it('serves Studio SPA on catch-all routes like /admin/studio/login', async () => {
    const mockEvent: any = {
      method: 'GET',
      headers: {
        host: 'localhost:3000',
        ...ADMIN_HEADERS,
      },
      node: {
        req: {
          headers: { host: 'localhost:3000', ...ADMIN_HEADERS },
          url: '/admin/studio/login',
          socket: { encrypted: false },
        },
      },
    }

    const response = await catchAllHandler(mockEvent)
    expect(response.status).toBe(200)
    expect(response.headers.get('content-type')).toContain('text/html')

    const html = await response.text()
    expect(html).toContain('Heimdall Identity Studio')
  })

  it('responds to the health check for a platform administrator at /admin/studio/api/health', async () => {
    const mockEvent: any = {
      method: 'GET',
      headers: {
        host: 'localhost:3000',
        accept: 'application/json',
        ...ADMIN_HEADERS,
      },
      node: {
        req: {
          headers: { host: 'localhost:3000', accept: 'application/json', ...ADMIN_HEADERS },
          url: '/admin/studio/api/health',
          socket: { encrypted: false },
        },
      },
    }

    const response = await catchAllHandler(mockEvent)
    expect(response.status).toBe(200)
    const json = await response.json()
    expect(json.status).toBe('ok')
    expect(json.system).toBeDefined()
  })

  it('rejects requests without a Heimdall session to protected Studio endpoints with 401', async () => {
    for (const url of ['/admin/studio/api/config', '/admin/studio/api/events/status', '/admin/studio/api/health']) {
      await expect(handleStudioEvent(studioRequest(url, {}))).rejects.toMatchObject({ statusCode: 401 })
    }
  })

  it('instantiates Drizzle events provider supporting ingest, query, count and healthCheck', async () => {
    const provider = createDrizzleEventsProvider()
    expect(provider).toBeDefined()
    expect(typeof provider.ingest).toBe('function')
    expect(typeof provider.query).toBe('function')
    expect(typeof provider.count).toBe('function')
    expect(typeof provider.healthCheck).toBe('function')

    const isHealthy = await provider.healthCheck()
    expect(isHealthy).toBe(true)

    const testEvent = {
      id: crypto.randomUUID(),
      type: 'test.event',
      timestamp: new Date(),
      status: 'success' as const,
      userId: 'test-user-id',
      source: 'app' as const,
      display: {
        message: 'Unit test event verification',
        severity: 'info' as const,
      },
    }

    await provider.ingest(testEvent)
    const queryResult = await provider.query({ type: 'test.event', limit: 5 })
    expect(queryResult.events.map(e => e.id)).toContain(testEvent.id)
  })
})
