/**
 * The connectivity banner's text (UI review r10, offline for 20 s: nothing told the user, a click on a row did nothing,
 * and back online nothing refreshed). Vue-free and tested; `composables/useConnectivity.ts` feeds it and
 * `components/layout/ConnectivityBanner.vue` shows it in the dashboard layout.
 */
import { formatTime } from './dateFormat'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/** The live (SignalR) connection as `HeimdallSignalRMaintenanceProvider` reports it. */
export type LiveConnectionState = 'idle' | 'connecting' | 'connected' | 'reconnecting' | 'disconnected'

export interface ConnectivityInput {
  online: boolean
  live: LiveConnectionState
  /** When the browser went offline (ISO), null while online. */
  offlineSince: string | null
  /** When the browser came back, while the "reconnected" notice is shown; else null. */
  reconnectedAt: string | null
  /** The page refreshed its data on reconnect (a page registered a refresh with `onReconnectRefresh`). */
  refreshed: boolean
  /** A navigation failed because its page code could not be loaded offline (the target path). */
  unavailablePath: string | null
  /** The live connection was up once in this tab (a hub that never connected is not "interrupted"). */
  liveWasConnected: boolean
}

export type ConnectivityTone = 'offline' | 'warning' | 'ok'

export interface ConnectivityBanner {
  tone: ConnectivityTone
  text: string
  /** Offer "Reload page" (back online, but the page has no refresh of its own). */
  offerReload: boolean
}

/** The English sentence for a page that cannot open offline (the banner shows `auth.connectivity.pageUnavailable`). */
export const PAGE_UNAVAILABLE_OFFLINE = 'This page is not available offline. It opens once the connection is back.'

/** The banner for the state in the current language, or null when there is nothing to say. */
export function connectivityBanner(input: ConnectivityInput): ConnectivityBanner | null {
  const locale = currentAppLocale()
  if (!input.online) {
    const text = input.unavailablePath
      ? translate(locale, 'auth.connectivity.pageUnavailable')
      : input.offlineSince
        ? translate(locale, 'auth.connectivity.offlineSince', { time: formatTime(input.offlineSince) })
        : translate(locale, 'auth.connectivity.offline')
    return { tone: 'offline', text, offerReload: false }
  }
  if (input.reconnectedAt) {
    return input.refreshed
      ? { tone: 'ok', text: translate(locale, 'auth.connectivity.refreshed'), offerReload: false }
      : { tone: 'ok', text: translate(locale, 'auth.connectivity.reconnected'), offerReload: true }
  }
  if (input.liveWasConnected && (input.live === 'reconnecting' || input.live === 'disconnected')) {
    return {
      tone: 'warning',
      text: translate(locale, input.live === 'reconnecting' ? 'auth.connectivity.liveReconnecting' : 'auth.connectivity.liveStopped'),
      offerReload: input.live === 'disconnected'
    }
  }
  return null
}

/** True for the error a lazy page chunk throws when it cannot be fetched (offline, or a deploy replaced it). */
export function isChunkLoadError(error: unknown): boolean {
  const message = error instanceof Error ? error.message : String(error ?? '')
  return /Failed to fetch dynamically imported module|Importing a module script failed|error loading dynamically imported module|Loading chunk \S+ failed/i.test(message)
}
