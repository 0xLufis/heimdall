import { getCurrentInstance, onBeforeUnmount, ref, type Ref } from 'vue'
import type { LiveConnectionState } from '~/utils/connectivity'

/**
 * One connectivity state per tab (module-level, not per component): the browser's online flag, the live (SignalR)
 * connection, and the pages' refresh callbacks for a reconnect. The dashboard layout's `ConnectivityBanner` shows it;
 * pages register their reload with {@link onReconnectRefresh}.
 */
const online = ref(typeof navigator === 'undefined' ? true : navigator.onLine)
const offlineSince = ref<string | null>(null)
const reconnectedAt = ref<string | null>(null)
const refreshed = ref(false)
const unavailablePath = ref<string | null>(null)
const live = ref<LiveConnectionState>('idle')
const liveWasConnected = ref(false)
const refreshers = new Set<() => unknown>()

/** Called by the SignalR provider on every state change of the hub connection. */
export function setLiveConnectionState(state: LiveConnectionState) {
  live.value = state
  if (state === 'connected') liveWasConnected.value = true
}

/** A navigation whose page chunk could not be loaded while offline (the banner says so). */
export function markPageUnavailableOffline(path: string) {
  unavailablePath.value = path
}

/** Registers `refresh` to run when the connection comes back, for the lifetime of the calling component. */
export function onReconnectRefresh(refresh: () => unknown) {
  refreshers.add(refresh)
  if (getCurrentInstance()) onBeforeUnmount(() => { refreshers.delete(refresh) })
  return () => { refreshers.delete(refresh) }
}

/** Runs the registered refreshes; false when no page registered one (the banner then offers a reload). */
async function runRefreshers(): Promise<boolean> {
  if (refreshers.size === 0) return false
  await Promise.allSettled([...refreshers].map(async fn => fn()))
  return true
}

const RECONNECTED_NOTICE_MS = 5000
let noticeTimer: ReturnType<typeof setTimeout> | null = null

/** Browser `offline` event. */
export function handleOffline(now: Date = new Date()) {
  online.value = false
  offlineSince.value = now.toISOString()
  reconnectedAt.value = null
  if (noticeTimer) { clearTimeout(noticeTimer); noticeTimer = null }
}

/** Browser `online` event: refresh the page's data and show "Reconnected" for a few seconds. */
export async function handleOnline(now: Date = new Date()) {
  online.value = true
  offlineSince.value = null
  reconnectedAt.value = now.toISOString()
  refreshed.value = await runRefreshers()
  if (noticeTimer) clearTimeout(noticeTimer)
  // A page that could not open offline stays named until the user goes there again; a refreshed page clears soon.
  noticeTimer = setTimeout(() => { reconnectedAt.value = null; noticeTimer = null }, refreshed.value ? RECONNECTED_NOTICE_MS : RECONNECTED_NOTICE_MS * 3)
}

let listening = false
/** Attaches the window listeners once per tab (the layout's banner calls it). */
export function listenToConnectivity() {
  if (listening || typeof window === 'undefined') return
  listening = true
  online.value = navigator.onLine
  if (!online.value) handleOffline()
  window.addEventListener('offline', () => handleOffline())
  window.addEventListener('online', () => { void handleOnline() })
}

export interface ConnectivityState {
  online: Ref<boolean>
  offlineSince: Ref<string | null>
  reconnectedAt: Ref<string | null>
  refreshed: Ref<boolean>
  unavailablePath: Ref<string | null>
  live: Ref<LiveConnectionState>
  liveWasConnected: Ref<boolean>
}

export function useConnectivity(): ConnectivityState {
  return { online, offlineSince, reconnectedAt, refreshed, unavailablePath, live, liveWasConnected }
}
