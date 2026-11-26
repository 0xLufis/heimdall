import { clearOfflineTicketData } from '~/services/maintenance/OfflineQueueMaintenanceProvider'

/** The new-incident form's draft in `localStorage` (`pages/dashboard/tickets/new.vue`). */
export const NEW_INCIDENT_DRAFT_KEY = 'heimdall_new_incident_draft'

/** `localStorage` entries that hold a signed-in user's data and go at sign-out (the offline ticket queue of `useOfflineTickets`, unscoped and per organisation, and the draft). */
const SIGNED_IN_LOCAL_STORAGE_KEYS = [NEW_INCIDENT_DRAFT_KEY, 'heimdall_pending_tickets']
const SIGNED_IN_LOCAL_STORAGE_PATTERN = /^heimdall:[^:]*:pending_tickets$/

/**
 * Removes what the browser kept of the signed-in user at sign-out (security review r10 D-2), so the next person at a
 * shared shop-floor PC or tablet sees none of it: every Cache Storage cache (the service worker's, including what an
 * older worker stored of `/api` and Identity Studio answers), the offline tickets and queues (IndexedDB and
 * `localStorage`), and the ticket draft. Each part is attempted on its own; a failure is logged and never blocks the sign-out.
 */
export async function clearSignedInClientData(): Promise<void> {
  const results = await Promise.allSettled([clearCacheStorage(), clearOfflineTicketData(), clearLocalDrafts()])
  for (const result of results) {
    if (result.status === 'rejected') console.warn('[signOut] could not clear stored data:', result.reason)
  }
}

async function clearCacheStorage(): Promise<void> {
  if (typeof caches === 'undefined') return
  const keys = await caches.keys()
  await Promise.all(keys.map(key => caches.delete(key)))
}

async function clearLocalDrafts(): Promise<void> {
  if (typeof localStorage === 'undefined') return
  const scoped: string[] = []
  for (let i = 0; i < localStorage.length; i++) {
    const key = localStorage.key(i)
    if (key && SIGNED_IN_LOCAL_STORAGE_PATTERN.test(key)) scoped.push(key)
  }
  for (const key of [...SIGNED_IN_LOCAL_STORAGE_KEYS, ...scoped]) localStorage.removeItem(key)
}
