import { createError } from 'h3'
import { asFetchError, backendErrorMessage } from '../../app/utils/fetchError'

/** ErrorCode values of the backend's ApiError (`code`, numeric; `codeName`, its name). */
const INVALID_CREDENTIALS = 3001
const ACCESS_DENIED = 3003

const LOG_INTERVAL_MS = 60_000
const lastLogged = new Map<string, number>()

function logThrottled(message: string) {
  const now = Date.now()
  if (now - (lastLogged.get(message) ?? 0) < LOG_INTERVAL_MS) return
  lastLogged.set(message, now)
  console.error(message)
}

/**
 * Throws a 500 "server configuration error" (logged, at most once a minute per cause) when a backend
 * answer to a BFF kiosk call means the BFF itself is set up wrong, not that the kiosk was refused or the
 * backend is down:
 *  - 401 `InvalidCredentials`: the backend refused `HEIMDALL_BFF_SERVICE_KEY` (missing on the BFF, or
 *    different on the two sides, e.g. a half-done rotation);
 *  - 503 `AccessDenied`: the key is not configured on the backend;
 *  - with `badRequest`, any 400: the BFF sent what the backend cannot take, e.g. a
 *    `HEIMDALL_TERMINAL_TOKENS` ClientPc that is not a GUID.
 * Otherwise the kiosk would see its own 401 (and the pairing form, where a correct token is typed in
 * again for nothing), "backend unavailable", or "station not found". Does nothing for any other failure.
 */
export function rethrowBffConfigurationError(caught: unknown, call: string, options: { badRequest?: boolean } = {}): void {
  const err = asFetchError(caught)
  const status = Number(err.response?.status || err.statusCode || err.status) || 0
  const data = err.data
  const code = data?.code
  const codeName = data?.codeName
  let cause: string | null = null
  if (status === 401 && (code === INVALID_CREDENTIALS || codeName === 'InvalidCredentials')) {
    cause = 'the backend refused HEIMDALL_BFF_SERVICE_KEY (not set on the BFF, or different from the backend\'s)'
  } else if (status === 503 && (code === ACCESS_DENIED || codeName === 'AccessDenied')) {
    cause = 'HEIMDALL_BFF_SERVICE_KEY is not configured on the backend'
  } else if (status === 400 && options.badRequest) {
    cause = `the backend rejected the request as invalid: ${backendErrorMessage(data, 'bad request')} (check HEIMDALL_TERMINAL_TOKENS: <token>@<ClientPc GUID>)`
  }
  if (!cause) return
  logThrottled(`[terminal] server configuration error on ${call}: ${cause}`)
  throw createError({ statusCode: 500, statusMessage: 'Kiosk server configuration error. The administrator can find the cause in the web server log.' })
}

/** Test hook. */
export function resetBffConfigurationErrorLog() {
  lastLogged.clear()
}
