import type { H3Event, H3Error } from 'h3'
import { createError } from 'h3'
import { asFetchError, backendErrorMessage } from '../../app/utils/fetchError'

/**
 * The one time limit of a BFF -> backend call: JSON calls (`backendFetch`, `backendRequest`), the automation
 * forwarder and the streaming proxies (until the backend's response headers arrive). A call that does not answer
 * in time is a 504. Routes with known long-running backend work (machine import) pass a longer one.
 */
export const BACKEND_FETCH_TIMEOUT_MS = 10_000

/** Default message of a backend refusal that carries none. */
const DEFAULT_REJECTED_MESSAGE = 'Backend request rejected.'
/** Default message of an unreachable backend (never the internal address). */
export const BACKEND_UNAVAILABLE_MESSAGE = 'The Heimdall backend is currently unavailable.'

/** How a failed backend call is described ({@link backendError}). */
export interface BackendErrorContext {
  /** Logged with the failure, e.g. `GET /api/v1/tickets` or `ticket create`. */
  what: string
  /** Message of a 4xx whose body names none (default "Backend request rejected."). */
  rejectedMessage?: string
  /** Message of a 502 (default {@link BACKEND_UNAVAILABLE_MESSAGE}); routes say what did not happen. */
  unavailableMessage?: string
  /** The limit the call had, for the 504 message (default {@link BACKEND_FETCH_TIMEOUT_MS}). */
  timeoutMs?: number
  /** Where a 429's `Retry-After` is copied to. */
  event?: H3Event
}

/** True when a caught fetch failure is a timeout (ofetch's `timeout`, `AbortSignal.timeout`). */
export function isTimeoutError(caught: unknown): boolean {
  const err = asFetchError(caught)
  return err.name === 'TimeoutError' || err.cause?.name === 'TimeoutError'
}

/**
 * The BFF's single mapping of a failed backend call to the error a route throws (h3 `createError`, read by the app
 * through `app/utils/fetchError.ts`):
 * - a backend 4xx keeps its status, its message (`ApiError.message`, a ProblemDetails `detail` / `title`) as
 *   `statusMessage` and its body as `data`; a 429 passes `Retry-After` on;
 * - a timeout is 504;
 * - a backend 5xx or no answer is 502 with `unavailableMessage` (the backend address is not disclosed).
 */
export function backendError(caught: unknown, context: BackendErrorContext): H3Error {
  const err = asFetchError(caught)
  const statusCode = err.response?.status || err.statusCode || err.status
  if (statusCode && statusCode >= 400 && statusCode < 500) {
    if (statusCode === 429) {
      const retryAfter = err.response?.headers?.get?.('retry-after')
      if (retryAfter) context.event?.node?.res?.setHeader?.('Retry-After', retryAfter)
    }
    return createError({
      statusCode,
      statusMessage: backendErrorMessage(err.data, err.statusMessage || context.rejectedMessage || DEFAULT_REJECTED_MESSAGE),
      data: err.data
    })
  }
  if (isTimeoutError(caught)) {
    const timeoutMs = context.timeoutMs ?? BACKEND_FETCH_TIMEOUT_MS
    console.warn(`[backend] ${context.what} timed out after ${timeoutMs} ms`)
    return createError({ statusCode: 504, statusMessage: `The Heimdall backend did not answer within ${Math.round(timeoutMs / 1000)} s.` })
  }
  console.warn(`[backend] ${context.what} failed: ${statusCode ?? ''} ${err.message || caught}`)
  return createError({ statusCode: 502, statusMessage: context.unavailableMessage || BACKEND_UNAVAILABLE_MESSAGE })
}
