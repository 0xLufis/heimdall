import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'

/**
 * Security review r10 D-2: sign-out cleared neither Cache Storage (where the service worker had kept `/api` and
 * Identity Studio answers) nor the offline tickets and queue in IndexedDB nor the ticket draft, so the next person at
 * a shared browser read the previous user's data, and queued changes were replayed under the next user's session.
 */
const cleared = vi.hoisted(() => ({ stores: [] as string[], closed: 0 }))
// The app resolves `idb` from its own node_modules; this test file lives outside that tree.
vi.mock('../../../src/frontend/web/node_modules/idb/build/index.js', () => ({
  openDB: vi.fn(async () => ({
    transaction: (names: string[]) => ({
      objectStore: (name: string) => ({ clear: async () => { cleared.stores.push(name) } }),
      done: Promise.resolve(),
      names
    }),
    close: () => { cleared.closed++ }
  }))
}))

const WEB = resolve(__dirname, '../../../src/frontend/web')

describe('sign-out clears what the browser kept of the user (r10 D-2)', () => {
  const deleted: string[] = []

  beforeEach(() => {
    cleared.stores = []
    cleared.closed = 0
    deleted.length = 0
    vi.stubGlobal('caches', {
      keys: async () => ['heimdall-maintenance-v2', 'heimdall-maintenance-v3'],
      delete: async (key: string) => { deleted.push(key); return true }
    })
    vi.stubGlobal('indexedDB', {})
    localStorage.setItem('heimdall_new_incident_draft', '{"form":{"title":"A\'s draft"}}')
    localStorage.setItem('heimdall_pending_tickets', '[{"title":"queued by A"}]')
    localStorage.setItem('heimdall:org-a:pending_tickets', '[{"title":"queued by A"}]')
    localStorage.setItem('heimdall-theme', 'dark')
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    localStorage.clear()
  })

  it('deletes every cache, empties the offline tickets and queues, and removes the ticket draft', async () => {
    const { clearSignedInClientData } = await import('../../../src/frontend/web/app/utils/signOutCleanup')
    await clearSignedInClientData()
    expect(deleted).toEqual(['heimdall-maintenance-v2', 'heimdall-maintenance-v3'])
    expect(cleared.stores.sort()).toEqual(['cached-tickets', 'offline-mutation-queue'])
    expect(cleared.closed).toBe(1)
    expect(localStorage.getItem('heimdall_new_incident_draft')).toBeNull()
    expect(localStorage.getItem('heimdall_pending_tickets')).toBeNull()
    expect(localStorage.getItem('heimdall:org-a:pending_tickets')).toBeNull()
    expect(localStorage.getItem('heimdall-theme')).toBe('dark')
  })

  it('still completes when one part fails', async () => {
    vi.stubGlobal('caches', { keys: async () => { throw new Error('blocked') }, delete: async () => true })
    const warn = vi.spyOn(console, 'warn').mockImplementation(() => {})
    const { clearSignedInClientData } = await import('../../../src/frontend/web/app/utils/signOutCleanup')
    await expect(clearSignedInClientData()).resolves.toBeUndefined()
    expect(localStorage.getItem('heimdall_new_incident_draft')).toBeNull()
    warn.mockRestore()
  })

  it('signOut awaits the cleanup before it leaves the page, and the draft page uses the same key', () => {
    const composable = readFileSync(resolve(WEB, 'app/composables/useAuthSession.ts'), 'utf8')
    const signOut = composable.slice(composable.indexOf('const signOut = async'))
    expect(signOut.indexOf('await clearSignedInClientData()')).toBeGreaterThan(0)
    expect(signOut.indexOf('await clearSignedInClientData()')).toBeLessThan(signOut.indexOf("window.location.href = '/auth/login'"))
    const page = readFileSync(resolve(WEB, 'app/pages/dashboard/tickets/new.vue'), 'utf8')
    expect(page).toContain('const DRAFT_KEY = NEW_INCIDENT_DRAFT_KEY')
  })
})
