import type { H3Event } from 'h3'
import { createError, getMethod, getRequestURL, isError } from 'h3'
import { sanitizeProxyPath, USER_PROXY_DROPPED_HEADERS } from './backendProxy'
import { backendBaseUrl } from './backendBaseUrl'
import { forwardedForHeaders } from './forwardedFor'
import { requestOrigin } from './crossSiteRequest'
import { proxyWithBodyLimit } from './requestBodyLimit'
import { BACKEND_FETCH_TIMEOUT_MS, BACKEND_UNAVAILABLE_MESSAGE, backendError } from './backendError'

/**
 * The web origin's transparent pass-through to the .NET backend: `/api/v1/**` (server/api/v1/[...path].ts) and the
 * SignalR HTTP legs `/hubs/**` (server/routes/hubs/[...path].ts). It does what the documented reverse proxy does for
 * the same paths (docs/guide/PRODUCTION_AND_STAGING_GUIDE.md), so a deployment with nginx in front and one that
 * publishes only the frontend container behave the same: the browser calls the backend on the web app's own origin.
 *
 * SECURITY: the call runs as whatever the browser sent, and as nothing else. The session cookie, `Origin`,
 * `Referer` and the `Sec-Fetch-*` headers are forwarded unchanged, so the backend's own checks are what protect it:
 * Better-Auth cookie validation (`BetterAuthHandler`), the cross-site request guard (`CrossSiteRequestGuard`), the
 * module gate (`ModuleGateMiddleware`, 503 `ModuleDisabled`), authorization policies and the tenant scope. This
 * proxy adds no credential of its own: no bearer token, no service key, no `X-Organization-Id`. Headers only the BFF
 * itself may send to the backend ({@link BFF_ONLY_HEADERS}) are removed from what a client sent (on `/hubs` also the
 * machine and automation keys, {@link HUB_DROPPED_HEADERS}), and the forwarding headers are replaced by the BFF's own
 * first-hand view ({@link FORWARDING_HEADERS}):
 * - `X-Forwarded-For`: the received chain plus the socket peer (./forwardedFor.ts), for the backend's rate limiter;
 * - `X-Forwarded-Host` / `X-Forwarded-Proto`: the `Host` the browser addressed and the scheme of the connection the
 *   BFF accepted, or, when the peer is a trusted proxy (`HEIMDALL_TRUSTED_PROXIES`, the list the BFF's own cross-site
 *   guard uses), that proxy's right-most `X-Forwarded-Proto` / `X-Forwarded-Host` (./crossSiteRequest.ts
 *   `requestOrigin`; security review r9 P2). The backend believes them only because the frontend container is a
 *   trusted proxy (`RateLimiting:TrustedProxies`, its fixed address in the compose files), and uses them as its own
 *   origin for the cross-site request guard, so behind a TLS proxy listed in `HEIMDALL_TRUSTED_PROXIES` the own origin
 *   is `https://host` also for browsers that send no `Sec-Fetch-Site`.
 *
 * Behaviour, like nginx's: the path is validated (400 for `..`, encoded separators; ./backendProxy.ts
 * `sanitizeProxyPath`); the query string goes along unchanged; the request body is streamed, never buffered, and
 * cut at `maxBodyBytes` (413); the backend's answer, errors included, is streamed back with its status and headers;
 * nothing is retried. A read (GET, HEAD, OPTIONS) whose response headers do not arrive within `readTimeoutMs` is 504
 * ({@link BACKEND_FETCH_TIMEOUT_MS} for `/api/v1`, none for the hub's long polling); writes have no limit (it would
 * include the upload). An unreachable backend is 502 without its address (./backendError.ts).
 */

/** Headers only the BFF sends to the backend (its kiosk service key and the workstation certificate it vouches for). */
export const BFF_ONLY_HEADERS = ['x-heimdall-service-key', 'x-heimdall-workstation-certificate'] as const

/**
 * Machine and automation credentials a hub request never carries (security review r8 I1). The hub serves signed-in
 * users by their session cookie only; the agent key, machine identifier, automation / extension keys and a tenant
 * header have no meaning there, so `/hubs` drops what `/api/proxy`-style user calls drop
 * (`USER_PROXY_DROPPED_HEADERS`, ./backendProxy.ts), except the cookie the backend authenticates the hub with.
 * `/api/v1` keeps them: agent-key endpoints (diagnostic snapshots, agent tickets) and `X-Api-Key` callers are
 * legitimate there and reach the backend the same way through the reverse proxy.
 */
export const HUB_DROPPED_HEADERS = USER_PROXY_DROPPED_HEADERS.filter(header => header !== 'cookie')

/** Client-sent forwarding headers; replaced by the BFF's own values, never relayed as the client wrote them. */
export const FORWARDING_HEADERS = ['forwarded', 'x-forwarded-for', 'x-forwarded-host', 'x-forwarded-proto', 'x-forwarded-port', 'x-forwarded-prefix', 'x-real-ip'] as const

/**
 * The largest request body any backend endpoint accepts (`StationModelController.MaxRequestBytes`, a 50 MiB model
 * plus multipart overhead). The backend enforces each endpoint's own, smaller limit; this one only bounds what the
 * BFF streams before the backend has said no.
 */
export const PASS_THROUGH_MAX_BODY_BYTES = 50 * 1024 * 1024 + 64 * 1024

const READ_METHODS = new Set(['GET', 'HEAD', 'OPTIONS'])

/** Options of {@link passThroughToBackend}. */
export interface PassThroughOptions {
  /** Request body limit in bytes (413 above it). */
  maxBodyBytes: number
  /** Time limit for the response headers of a read; undefined for none. */
  readTimeoutMs?: number
  /** Logged with a failure, e.g. `api/v1`. */
  label: string
}

/** The headers the BFF sets on a passed-through request (exported for the tests). */
export function passThroughForwardingHeaders(event: H3Event): Record<string, string> {
  // The origin the browser addressed: the BFF's own connection, or a trusted proxy's X-Forwarded-Proto / -Host
  // (HEIMDALL_TRUSTED_PROXIES, as the BFF's own cross-site guard decides; security review r9 P2: behind a TLS proxy the
  // socket's "http" made the backend's own origin http://host, so a browser without Sec-Fetch-Site was refused).
  // A client's own X-Forwarded-* is never believed.
  const { scheme, host } = requestOrigin(event)
  return {
    ...forwardedForHeaders(event),
    'X-Forwarded-Host': host,
    'X-Forwarded-Proto': scheme
  }
}

/** True when the proxied call gave up waiting for the backend (sendProxy's 502 wraps the `TimeoutError`). */
function timedOut(err: unknown): boolean {
  const cause = (err as { cause?: { name?: string; cause?: { name?: string } } })?.cause
  return cause?.name === 'TimeoutError' || cause?.cause?.name === 'TimeoutError'
}

/**
 * Passes the request on to `${BACKEND_API_URL}/{prefix}/{subPath}?{query}` as described above, answering with the
 * backend's response. Throws 400 (unsafe path), 413 (body over the limit), 504 (a read timed out) or 502 (backend
 * unreachable).
 */
export async function passThroughToBackend(event: H3Event, prefix: 'api/v1' | 'hubs', subPath: string | undefined, options: PassThroughOptions) {
  const safePath = sanitizeProxyPath(subPath)
  if (safePath === null) throw createError({ statusCode: 400, statusMessage: 'Invalid backend path.' })
  const target = `${backendBaseUrl()}/${prefix}${safePath ? `/${safePath}` : ''}${getRequestURL(event).search}`

  const forwarding = passThroughForwardingHeaders(event)
  const received = event.node.req.headers
  // h3's proxy headers leave out `accept`; content negotiation is the backend's, so it goes along.
  const accept = received.accept
  const dropped = prefix === 'hubs' ? [...BFF_ONLY_HEADERS, ...FORWARDING_HEADERS, ...HUB_DROPPED_HEADERS] : [...BFF_ONLY_HEADERS, ...FORWARDING_HEADERS]
  for (const header of dropped) delete received[header]
  const headers: Record<string, string> = { ...forwarding }
  if (accept) headers.Accept = Array.isArray(accept) ? accept.join(', ') : accept

  const read = READ_METHODS.has(getMethod(event))
  try {
    return await proxyWithBodyLimit(event, target, {
      headers,
      maxBodyBytes: options.maxBodyBytes,
      ...(read && options.readTimeoutMs ? { headersTimeoutMs: options.readTimeoutMs } : {})
    })
  } catch (err: unknown) {
    if (isError(err) && err.statusCode === 413) throw err
    const what = `[${options.label}] ${getMethod(event)} /${prefix}/${safePath}`
    if (timedOut(err)) throw backendError({ name: 'TimeoutError' }, { what, timeoutMs: options.readTimeoutMs ?? BACKEND_FETCH_TIMEOUT_MS })
    throw backendError((err as { cause?: unknown })?.cause ?? err, { what, unavailableMessage: BACKEND_UNAVAILABLE_MESSAGE })
  }
}
