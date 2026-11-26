import type { H3Event } from 'h3'
import { createError } from 'h3'
import { backendAuthHeaders, sanitizeProxyPath } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { BACKEND_FETCH_TIMEOUT_MS, backendError } from './backendError'

// Re-exported: callers and tests import the limit from here.
export { BACKEND_FETCH_TIMEOUT_MS } from './backendError'

/** Options of {@link backendRequest} and {@link backendFetch}. */
export interface BackendRequestOptions {
  method?: 'GET' | 'POST' | 'PUT' | 'PATCH' | 'DELETE'
  body?: unknown
  query?: Record<string, unknown>
  /** 'text' for endpoints answering PEM or other non-JSON text (default: by content type). */
  responseType?: 'json' | 'text'
  /** Overrides {@link BACKEND_FETCH_TIMEOUT_MS} for this call. */
  timeoutMs?: number
  /** Automatic retries (ofetch default: GETs only). */
  retry?: number
  /** Message of a 4xx without one (`BackendErrorContext.rejectedMessage`). */
  rejectedMessage?: string
  /** Message of a 502 (`BackendErrorContext.unavailableMessage`). */
  unavailableMessage?: string
  /** Extra request headers (e.g. `If-Match`); the caller's credential headers win over them. */
  headers?: Record<string, string>
  /** Receives the backend's response headers of a successful call (e.g. its `ETag`). */
  onResponseHeaders?: (headers: Headers) => void
}

/**
 * A JSON call to `${BACKEND_API_URL}/api/v1/{path}` with exactly the given headers, failing as {@link backendError}
 * describes; the path is validated so it cannot escape `/api/v1` (400). For calls that do not run as the session
 * user (BFF service key, automation key, the dev kiosk) or that already hold the caller's headers
 * (`ticketCallerFor`); plain session calls use {@link backendFetch}.
 */
export async function backendRequest<T = unknown>(
  event: H3Event | undefined,
  path: string,
  headers: Record<string, string>,
  options: BackendRequestOptions = {}
): Promise<T> {
  const safePath = sanitizeProxyPath(path)
  if (safePath === null || safePath === '') {
    throw createError({ statusCode: 400, statusMessage: 'Invalid backend path.' })
  }
  const timeoutMs = options.timeoutMs ?? BACKEND_FETCH_TIMEOUT_MS
  try {
    return await $fetch<T>(`${backendBaseUrl()}/api/v1/${safePath}`, {
      method: options.method || 'GET',
      body: options.body as any,
      query: options.query,
      headers: { ...options.headers, ...headers },
      ...(options.onResponseHeaders ? { onResponse: ({ response }: { response: Response }) => { if (response.ok) options.onResponseHeaders!(response.headers) } } : {}),
      ...(options.responseType ? { responseType: options.responseType } : {}),
      ...(options.retry !== undefined ? { retry: options.retry } : {}),
      redirect: 'manual',
      timeout: timeoutMs
    })
  } catch (caught) {
    throw backendError(caught, {
      what: `${options.method || 'GET'} /api/v1/${safePath}`,
      event,
      timeoutMs,
      rejectedMessage: options.rejectedMessage,
      unavailableMessage: options.unavailableMessage
    })
  }
}

/**
 * Server-side JSON call to the .NET backend on behalf of the current user, for BFF routes
 * that need to reshape the request/response (the browser calls pure pass-throughs on `/api/v1` itself).
 *
 * Mirrors `backendProxy.ts` security properties:
 * - the bearer token comes from the Better-Auth session only, and the backend takes the organisation from that
 *   session (no tenant header is sent); 401 without a session;
 * - the path is validated so it cannot escape `/api/v1`;
 * - backend errors (401/403/404/...) are re-thrown with their status instead of being
 *   swallowed, so the BFF never silently "succeeds" against local state ({@link backendError});
 * - a call that does not answer within `timeoutMs` (default {@link BACKEND_FETCH_TIMEOUT_MS}) is a 504.
 */
export async function backendFetch<T = unknown>(event: H3Event, path: string, options: BackendRequestOptions = {}): Promise<T> {
  const safePath = sanitizeProxyPath(path)
  if (safePath === null || safePath === '') {
    throw createError({ statusCode: 400, statusMessage: 'Invalid backend path.' })
  }
  // Same caller headers as every other backend call (the session bearer only).
  const headers = await backendAuthHeaders(event)
  if (!headers.Authorization) {
    throw createError({ statusCode: 401, statusMessage: 'Unauthorized: Authentication required' })
  }
  return backendRequest<T>(event, path, headers, options)
}
