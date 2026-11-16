import type { H3Event } from 'h3'
import { createError } from 'h3'
import { asFetchError, backendErrorMessage } from '../../app/utils/fetchError'

/**
 * Passes a backend 429 on to the BFF's caller: same status, the backend's message and its
 * `Retry-After` (set on the response of `event`), so the client learns when to try again instead of
 * reading a 502 / 503 and retrying at once. Does nothing for any other failure.
 */
export function rethrowRateLimited(event: H3Event | null | undefined, caught: unknown): void {
  const err = asFetchError(caught)
  const status = Number(err?.response?.status || err?.statusCode || err?.status) || 0
  if (status !== 429) return
  const retryAfter = err?.response?.headers?.get?.('retry-after')
  if (retryAfter) event?.node?.res?.setHeader?.('Retry-After', retryAfter)
  throw createError({ statusCode: 429, statusMessage: backendErrorMessage(err?.data, 'Too many requests.'), data: err?.data })
}
