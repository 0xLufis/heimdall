import type { H3Event } from 'h3'
import { createError, setResponseHeader } from 'h3'
import { backendAuthHeaders, sanitizeProxyPath } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { asFetchError, backendErrorMessage } from '../../app/utils/fetchError'

/** Default time a backend call may take before the BFF gives up (504). */
export const BACKEND_FETCH_TIMEOUT_MS = 10_000

/**
 * Server-side JSON call to the .NET backend on behalf of the current user, for BFF routes
 * that need to reshape the request/response (pure pass-throughs should use `proxyToBackend`).
 *
 * Mirrors `backendProxy.ts` security properties:
 * - the bearer token and `X-Organization-Id` come from the Better-Auth session only (a
 *   client-supplied tenant header is never forwarded);
 * - the path is validated so it cannot escape `/api/v1`;
 * - backend errors (401/403/404/...) are re-thrown with their status instead of being
 *   swallowed, so the BFF never silently "succeeds" against local state;
 * - a call that does not answer within `timeoutMs` (default {@link BACKEND_FETCH_TIMEOUT_MS}) is a
 *   504; routes with known long-running backend work (machine import) pass a longer one.
 */
export async function backendFetch<T = unknown>(
  event: H3Event,
  path: string,
  options: {
    method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
    body?: unknown
    query?: Record<string, unknown>
    /** 'text' for endpoints answering PEM or other non-JSON text (default: by content type). */
    responseType?: 'json' | 'text'
    /** Overrides {@link BACKEND_FETCH_TIMEOUT_MS} for this call. */
    timeoutMs?: number
  } = {}
): Promise<T> {
  const safePath = sanitizeProxyPath(path)
  if (safePath === null || safePath === '') {
    throw createError({ statusCode: 400, statusMessage: 'Invalid backend path.' })
  }

  // Same caller headers as every other backend call (session bearer + session organisation only).
  const headers = await backendAuthHeaders(event)
  if (!headers.Authorization) {
    throw createError({ statusCode: 401, statusMessage: 'Unauthorized: Authentication required' })
  }

  try {
    return await $fetch<T>(`${backendBaseUrl()}/api/v1/${safePath}`, {
      method: options.method || 'GET',
      body: options.body as any,
      query: options.query,
      headers,
      ...(options.responseType ? { responseType: options.responseType } : {}),
      redirect: 'manual',
      timeout: options.timeoutMs ?? BACKEND_FETCH_TIMEOUT_MS
    })
  } catch (caught) {
    const err = asFetchError(caught)
    const statusCode = err?.response?.status || err?.statusCode
    if (statusCode && statusCode < 500) {
      // Rate limited by the backend: the client learns when to try again, as from the backend itself.
      const retryAfter = statusCode === 429 ? err?.response?.headers?.get?.('retry-after') : null
      if (retryAfter && event?.node?.res) setResponseHeader(event, 'Retry-After', retryAfter)
      throw createError({
        statusCode,
        statusMessage: backendErrorMessage(err?.data, err?.statusMessage || 'Backend request rejected.'),
        data: err?.data
      })
    }
    const timeoutMs = options.timeoutMs ?? BACKEND_FETCH_TIMEOUT_MS
    if (err?.name === 'TimeoutError' || err?.cause?.name === 'TimeoutError') {
      console.warn(`[BackendFetch] /api/v1/${safePath} timed out after ${timeoutMs} ms`)
      throw createError({ statusCode: 504, statusMessage: `The Heimdall backend did not answer within ${Math.round(timeoutMs / 1000)} s.` })
    }
    console.warn(`[BackendFetch] /api/v1/${safePath} failed:`, err?.message || caught)
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
  }
}
