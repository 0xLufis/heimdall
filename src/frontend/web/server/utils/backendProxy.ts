import type { H3Event } from 'h3'
import { createError, getHeader, getMethod, getRequestURL, isError } from 'h3'
import { requestSession } from './requestSession'
import { BODY_LIMITS, proxyWithBodyLimit } from './requestBodyLimit'
import { readSessionCookie } from './sessionCookie'
import { backendBaseUrl } from './backendBaseUrl'
import { forwardedForHeaders } from './forwardedFor'
import { BACKEND_FETCH_TIMEOUT_MS, BACKEND_UNAVAILABLE_MESSAGE, backendError } from './backendError'

/**
 * Shared BFF → .NET backend reverse proxy.
 *
 * Security properties (all callers inherit these):
 * - The forwarded path is validated segment-by-segment; `.`/`..`, backslashes, NUL and
 *   percent-encoded separators are rejected so a caller cannot escape the mounted prefix
 *   (e.g. `/api/v1/lua/..%2F..%2Fadmin`).
 * - The call runs as the session: its bearer token, from which the backend takes the active organisation
 *   itself (`BetterAuthHandler`, only while the user is a member). No tenant header is sent, and a
 *   client-supplied `X-Organization-Id` is dropped (the backend does not read one).
 * - Only idempotent methods (GET/HEAD/OPTIONS) are retried; request bodies are single-use
 *   streams and replaying a POST could duplicate side effects.
 * - Failures are thrown like every backend call's (`backendError`): an invalid path is 400, a backend that
 *   sends no response headers to a GET / HEAD / OPTIONS within `BACKEND_FETCH_TIMEOUT_MS` is 504 (writes have no
 *   limit: it would include the upload), an unreachable one 502 (without the
 *   internal address). A backend response, refusals included, is streamed back as it is (status and body).
 * - `X-Forwarded-For` sent to the backend ends with the address the request's socket came from
 *   (./forwardedFor.ts), so the backend's per-caller rate limits count the client, not the BFF.
 * - Request bodies are streamed to the backend, not buffered, and cut at a limit (413;
 *   ./requestBodyLimit.ts): the backend's own default for user calls unless a route passes its own.
 */

const RETRYABLE_METHODS = new Set(['GET', 'HEAD', 'OPTIONS'])
const SAFE_SEGMENT = /^[A-Za-z0-9._~@:+-]+$/

/**
 * Returns the normalized relative path, or `null` when the path is unsafe. Exported for unit tests.
 *
 * SECURITY: the path is split into segments as received and each segment is decoded on its own, so decoding never
 * moves a segment boundary. An encoded `/` or `\` (`%2F`, `%5C`) is refused outright: callers build paths as
 * `tickets/${encodeURIComponent(id)}/…`, and an id holding a separator must not turn into extra segments
 * (`AgentCommand/a%2Fb/update-config` used to be forwarded as `AgentCommand/a/b/update-config`). After decoding, a
 * segment must be a plain name (`SAFE_SEGMENT`: no `%`, so double encoding is refused too) and not `.` or `..`.
 */
export function sanitizeProxyPath(rawPath: string | undefined | null): string | null {
  if (!rawPath) return ''
  if (rawPath.includes('\\') || /%2f|%5c/i.test(rawPath)) return null

  const segments: string[] = []
  for (const raw of rawPath.split('/')) {
    if (raw.length === 0) continue
    let segment: string
    try {
      segment = decodeURIComponent(raw)
    } catch {
      return null
    }
    if (segment === '.' || segment === '..' || !SAFE_SEGMENT.test(segment)) return null
    segments.push(encodeURIComponent(segment))
  }
  return segments.join('/')
}

/**
 * The session bearer and the session's active organisation, from the request's one session lookup
 * ({@link requestSession}, shared with the API guard). Without a valid session the raw cookie / bearer token is
 * forwarded as it is, so the backend rejects it. The organisation is for the BFF's own scoping (ticket cache);
 * the backend reads it from the session.
 */
async function resolveAuthContext(event: H3Event): Promise<{ token?: string; orgId?: string }> {
  // Synthetic events (internal calls, tests) may carry no request headers at all.
  if (!event?.node?.req?.headers) return {}
  const rawToken =
    readSessionCookie(event) ||
    getHeader(event, 'authorization')?.replace(/^Bearer\s+/i, '')
  if (!rawToken) return {}

  // Better-Auth cookies are `<token>.<signature>`; the backend validates the bare token.
  const bareToken = rawToken.trim().split('.')[0]
  const session = (await requestSession(event))?.session as { token?: string; activeOrganizationId?: string | null } | undefined
  return { token: session?.token || bareToken, orgId: session?.activeOrganizationId ?? undefined }
}

/** The session's active organisation (never a client-supplied header); `null` without one. */
export async function sessionOrganizationId(event: H3Event): Promise<string | null> {
  const { orgId } = await resolveAuthContext(event)
  return orgId ?? null
}

/**
 * Headers that make a backend call run as the caller: the session bearer (the backend takes the active
 * organisation from that session) and `X-Forwarded-For`. Empty without a session, so the backend rejects the
 * call instead of treating it as anonymous dev traffic.
 */
export async function backendAuthHeaders(event: H3Event): Promise<Record<string, string>> {
  const { token } = await resolveAuthContext(event)
  const headers: Record<string, string> = {}
  if (token) headers.Authorization = `Bearer ${token}`
  // Only with a session: without one the result stays empty and the backend rejects the call.
  if (token) Object.assign(headers, forwardedForHeaders(event))
  return headers
}

/**
 * The BFF's machine-to-machine credential (`HEIMDALL_BFF_SERVICE_KEY`, header
 * `X-Heimdall-Service-Key`) for backend endpoints that serve callers without a user session (kiosk
 * workstation identity and workstation tickets). Empty when unset: the backend then lets the call
 * through only in Development / Test and answers 503 elsewhere. Never sent on user-session calls.
 */
export function bffServiceKeyHeaders(): Record<string, string> {
  const key = process.env.HEIMDALL_BFF_SERVICE_KEY?.trim()
  return key ? { 'X-Heimdall-Service-Key': key } : {}
}

/** Client headers a user-session proxy call never passes on (the session bearer replaces `authorization`). */
export const USER_PROXY_DROPPED_HEADERS = ['cookie', 'x-organization-id', 'x-heimdall-service-key', 'x-heimdall-agent-key', 'x-heimdall-machine-identifier', 'x-api-key', 'x-extension-key'] as const

/** A 413 from the body limit, answered as such instead of as an unreachable backend. */
function bodyTooLarge(err: unknown) {
  return isError(err) && err.statusCode === 413
}

/**
 * Proxies the current request to `${BACKEND_API_URL}/api/${prefix}/${subPath}` preserving the
 * original query string (including repeated keys). `maxBodyBytes`: the request body limit (default: the
 * backend's own default limit).
 */
export async function proxyToBackend(event: H3Event, prefix: string, subPath: string | undefined, label = 'Proxy', maxBodyBytes: number = BODY_LIMITS.backend) {
  const safePath = sanitizeProxyPath(subPath)
  if (safePath === null) throw createError({ statusCode: 400, statusMessage: 'Invalid proxy path.' })

  const search = getRequestURL(event).search
  const target = `${backendBaseUrl()}/api/${prefix}${safePath ? `/${safePath}` : ''}${search}`
  // The client address goes along with or without a session (a rejected call is rate-limited too);
  // it replaces whatever `X-Forwarded-For` the client sent.
  const headers = { ...forwardedForHeaders(event), ...await backendAuthHeaders(event) }

  // Never forward a client-chosen tenant header, the raw cookie jar or machine credentials upstream: the
  // call runs as the session (bearer and organisation above) and nothing else. A browser that sent
  // `X-Heimdall-Agent-Key` / `X-Heimdall-Service-Key` could otherwise reach the backend's machine
  // endpoints (which sit behind the BFF) through a BFF route.
  // The limit counts until the backend's response headers, which for a request with a body includes the upload and
  // the backend's work on it (a 50 MB model, an AD import): only bodiless reads get it, writes keep none.
  const bodiless = RETRYABLE_METHODS.has(getMethod(event))
  const opts = { headers, maxBodyBytes, ...(bodiless ? { headersTimeoutMs: BACKEND_FETCH_TIMEOUT_MS } : {}) }
  for (const header of USER_PROXY_DROPPED_HEADERS) delete event.node.req.headers[header]

  try {
    return await proxyWithBodyLimit(event, target, opts)
  } catch (firstErr: unknown) {
    if (bodyTooLarge(firstErr)) throw firstErr
    let err = firstErr
    // Single retry for transient backend restarts / hot reloads; not after a timeout (it would only double the wait).
    if (RETRYABLE_METHODS.has(getMethod(event)) && !timedOut(err)) {
      await new Promise(resolve => setTimeout(resolve, 250))
      try {
        return await proxyWithBodyLimit(event, target, opts)
      } catch (retryErr: unknown) {
        err = retryErr
      }
    }
    throw proxyFailure(err, `[${label}] /api/${prefix}/${safePath}`)
  }
}

/** True when the proxied call gave up waiting for the backend (sendProxy's 502 wraps the `TimeoutError`). */
function timedOut(err: unknown): boolean {
  const cause = (err as { cause?: { name?: string; cause?: { name?: string } } })?.cause
  return cause?.name === 'TimeoutError' || cause?.cause?.name === 'TimeoutError'
}

/** The error a failed proxy call throws: 504 after the time limit, else 502 ({@link backendError}). */
function proxyFailure(err: unknown, what: string) {
  if (timedOut(err)) return backendError({ name: 'TimeoutError' }, { what, timeoutMs: BACKEND_FETCH_TIMEOUT_MS })
  return backendError((err as { cause?: unknown })?.cause ?? err, { what, unavailableMessage: BACKEND_UNAVAILABLE_MESSAGE })
}

/** Headers that carry a caller's identity or tenant; never forwarded on an anonymous proxy call. */
const CREDENTIAL_HEADERS = ['cookie', 'authorization', 'x-organization-id', 'x-heimdall-service-key', 'x-heimdall-agent-key', 'x-api-key']

/**
 * Proxies to `${BACKEND_API_URL}/api/${prefix}/${subPath}` without any caller credentials: for public
 * backend endpoints that authenticate the request themselves (task tracker webhooks: shared secret /
 * HMAC signature over the raw body, which is forwarded unchanged with the query string). Session
 * cookies, bearer tokens, tenant and machine keys a client sent are dropped. No retries (POST). The body
 * is limited to `maxBodyBytes` (default: the webhook limit, 1 MiB; 413 above it).
 */
export async function proxyToBackendAnonymous(event: H3Event, prefix: string, subPath: string | undefined, label = 'AnonymousProxy', maxBodyBytes: number = BODY_LIMITS.webhook) {
  const safePath = sanitizeProxyPath(subPath)
  if (safePath === null) throw createError({ statusCode: 400, statusMessage: 'Invalid proxy path.' })
  for (const header of CREDENTIAL_HEADERS) delete event.node.req.headers[header]
  const target = `${backendBaseUrl()}/api/${prefix}${safePath ? `/${safePath}` : ''}${getRequestURL(event).search}`
  try {
    // No credentials, but the caller's address: the backend limits these endpoints per client.
    const headers = forwardedForHeaders(event)
    if (!headers['X-Forwarded-For']) delete event.node.req.headers['x-forwarded-for']
    // Webhook deliveries are POSTs: no response time limit (see proxyToBackend).
    return await proxyWithBodyLimit(event, target, { headers, maxBodyBytes })
  } catch (err: unknown) {
    if (bodyTooLarge(err)) throw err
    throw proxyFailure(err, `[${label}] /api/${prefix}/${safePath}`)
  }
}
