/**
 * How the kiosk station terminal (`pages/terminal/machine/[id].vue`) explains a failed load and
 * how the workstation was authenticated (`workstation.authenticatedVia` of
 * `GET /api/terminal/machine/:id`).
 */

import { fetchErrorStatus, retryAfterSeconds } from '~/utils/fetchError'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

export interface TerminalLoadFailure {
  /** Text shown on the pairing screen. */
  message: string
  /** 403 from the computer-certificate path: authenticated, but bound to other stations. */
  notAssigned: boolean
}

/**
 * The failure text for a rejected terminal load, in the app's language (`kiosk.connection` messages); `stationLabel`
 * names the requested station. A server's own message (404, 5xx) is shown as the server wrote it.
 */
export function describeTerminalLoadError(err: unknown, stationLabel: string): TerminalLoadFailure {
  const e = (err ?? {}) as { statusCode?: number, status?: number, statusMessage?: string, data?: { statusMessage?: string } }
  const status = e.statusCode ?? e.status
  const locale = currentAppLocale()
  const station = stationLabel.trim()
  if (status === 403) {
    return {
      message: station ? translate(locale, 'kiosk.connection.notAssigned', { station }) : translate(locale, 'kiosk.connection.notAssignedUnnamed'),
      notAssigned: true
    }
  }
  if (status === 401) {
    return { message: translate(locale, 'kiosk.connection.tokenInvalid'), notAssigned: false }
  }
  if (status === 429) {
    const seconds = retryAfterSeconds(err)
    const message = seconds === null
      ? translate(locale, 'kiosk.connection.tooManyRequests')
      : translate(locale, 'kiosk.connection.tooManyRequestsIn', { seconds })
    return { message, notAssigned: false }
  }
  return { message: e.statusMessage || e.data?.statusMessage || translate(locale, 'kiosk.connection.loadFailed'), notAssigned: false }
}

/** True when the BFF let the terminal in without any authentication (development bypass). */
export function isDevBypass(response: unknown): boolean {
  const workstation = (response as { workstation?: { authenticatedVia?: unknown } } | null)?.workstation
  return workstation?.authenticatedVia === 'DevBypass'
}

/**
 * True when a failed terminal load means the credentials were refused (401 / 403), so the page shows
 * the pairing form. Anything else (404 station not found, 5xx while the backend restarts, network
 * errors) is not an authentication problem: the page shows the error and keeps polling.
 */
export function needsTerminalPairing(status: number | undefined): boolean {
  return status === 401 || status === 403
}

/** How long the terminal waits after a 429 that names no `Retry-After`. */
export const TERMINAL_RATE_LIMIT_WAIT_MS = 60_000
/** How often a terminal whose credentials were refused asks again on its own (a pairing attempt asks at once). */
export const TERMINAL_REFUSED_POLL_MS = 30_000

/**
 * How long the terminal's 4 s poll stays quiet after a failed load:
 *  - 429: until the `Retry-After` the server named (at least 5 s, at most 10 min; 60 s without one).
 *    The backend counts refused station lookups per address, so asking again at once only extends the wait;
 *  - 401 / 403: 30 s. The pairing form is on screen; nothing changes until someone pairs the terminal
 *    or binds the station, and every refused poll counts against that limit;
 *  - anything else (station not found, backend restarting): 0, the normal poll goes on.
 */
export function terminalRetryDelayMs(err: unknown): number {
  const status = fetchErrorStatus(err)
  if (status === 429) {
    const seconds = retryAfterSeconds(err)
    return seconds === null ? TERMINAL_RATE_LIMIT_WAIT_MS : Math.min(Math.max(seconds, 5), 600) * 1000
  }
  return needsTerminalPairing(status) ? TERMINAL_REFUSED_POLL_MS : 0
}
