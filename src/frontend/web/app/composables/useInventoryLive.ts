import { ref, shallowRef, onMounted, onUnmounted, getCurrentInstance } from 'vue'
import { getMaintenanceService } from '~/services/maintenance'
import { asFetchError } from '~/utils/fetchError'

let maintenanceEventUnsub: (() => void) | null = null
let pollTimer: ReturnType<typeof setInterval> | null = null
/**
 * What changed since the last refresh: the items named by the coalesced InventoryUpdated events, or
 * `itemIds: null` when one of them named none (agent reports, imports, polling): everything may have.
 */
export interface InventoryChange {
  itemIds: string[] | null
  sources: string[]
}

const subscribers = new Set<(change: InventoryChange) => void>()
let pendingIds: Set<string> | null = new Set()
let pendingSources = new Set<string>()

/** Adds one hub event to the change the next refresh reports. */
export const recordInventoryEvent = (event: { source?: string; itemIds?: unknown }) => {
  if (event.source) pendingSources.add(event.source)
  const ids = Array.isArray(event.itemIds) ? event.itemIds.filter((id): id is string => typeof id === 'string') : null
  if (!ids || ids.length === 0) pendingIds = null
  else if (pendingIds) for (const id of ids) pendingIds.add(id)
}

/** The change collected since the last refresh, and a fresh one started (exported for tests). */
export const takePendingChange = (): InventoryChange => {
  const change = { itemIds: pendingIds ? [...pendingIds] : null, sources: [...pendingSources] }
  pendingIds = new Set()
  pendingSources = new Set()
  return change
}
const isLiveConnected = ref<boolean>(false)
// Shallow: every hub message (~60 a second) lands here, and nothing reads into it deeply.
const lastEvent = shallowRef<any>(null)
const lastSyncedAt = ref<Date>(new Date())
let activeInstances = 0

/**
 * The backend sends InventoryUpdated for every agent heartbeat, several times a second on a busy plant,
 * and every subscriber refetches its whole dataset. Updates are therefore coalesced: the first refreshes
 * at once, and any that follow within the window collapse into one trailing refresh.
 */
export const INVENTORY_REFRESH_COALESCE_MS = 3000
let refreshTimer: ReturnType<typeof setTimeout> | null = null
let lastRefreshAt = 0

const notifySubscribers = (change: InventoryChange = { itemIds: null, sources: [] }) => {
  lastSyncedAt.value = new Date()
  subscribers.forEach((cb) => {
    try {
      cb(change)
    } catch (err) {
      console.error('Error executing inventory refresh callback:', err)
    }
  })
}

const scheduleRefresh = () => {
  if (refreshTimer) return // a refresh is already pending and will include this update
  const wait = Math.max(0, lastRefreshAt + INVENTORY_REFRESH_COALESCE_MS - Date.now())
  refreshTimer = setTimeout(() => {
    refreshTimer = null
    lastRefreshAt = Date.now()
    notifySubscribers(takePendingChange())
  }, wait)
}

const cancelScheduledRefresh = () => {
  if (refreshTimer) {
    clearTimeout(refreshTimer)
    refreshTimer = null
  }
}

export const useInventoryLive = () => {
  const connectionError = ref<string | null>(null)

  const connectSignalR = async () => {
    if (typeof window === 'undefined') return

    // Subscribe to central maintenance service event stream
    if (!maintenanceEventUnsub) {
      try {
        const maintenanceService = getMaintenanceService()
        maintenanceEventUnsub = maintenanceService.subscribeToEvents((event) => {
          lastEvent.value = event
          isLiveConnected.value = true
          if (event.type === 'InventoryUpdated') {
            recordInventoryEvent(event)
            scheduleRefresh()
          }
        })
        isLiveConnected.value = true
      } catch (caught) {
        const e = asFetchError(caught)
        connectionError.value = e?.message || 'Failed to initialize maintenance service'
      }
    }
  }

  const stopPolling = () => {
    if (pollTimer) {
      clearInterval(pollTimer)
      pollTimer = null
    }
  }

  // Setup auto-poll fallback if SignalR is unavailable
  const startPolling = (intervalMs: number = 8000) => {
    if (typeof window === 'undefined') return
    stopPolling()
    pollTimer = setInterval(() => {
      // If SignalR is not connected, poll
      if (!isLiveConnected.value) {
        notifySubscribers()
      }
    }, intervalMs)
  }

  /** `callback` gets the coalesced {@link InventoryChange}; callers that refetch everything may ignore it. */
  const onInventoryUpdate = (callback: (change: InventoryChange) => void) => {
    subscribers.add(callback)
    if (getCurrentInstance()) {
      onUnmounted(() => {
        subscribers.delete(callback)
      })
    }
  }

  if (getCurrentInstance()) {
    onMounted(() => {
      // Every consumer loads its data on mount, so that counts as a refresh: an update arriving
      // right after (the hub sends them several times a second) becomes the trailing refresh
      // instead of an immediate second fetch of the same list.
      lastRefreshAt = Date.now()
      activeInstances++
      connectSignalR()
      startPolling()
    })

    onUnmounted(() => {
      activeInstances = Math.max(0, activeInstances - 1)
      if (activeInstances === 0) {
        stopPolling()
        cancelScheduledRefresh()
        if (maintenanceEventUnsub) {
          maintenanceEventUnsub()
          maintenanceEventUnsub = null
        }
        subscribers.clear()
        isLiveConnected.value = false
      }
    })
  }

  return {
    isLiveConnected,
    lastEvent,
    lastSyncedAt,
    connectionError,
    onInventoryUpdate,
    connectSignalR,
    notifySubscribers,
    startPolling,
    stopPolling
  }
}
