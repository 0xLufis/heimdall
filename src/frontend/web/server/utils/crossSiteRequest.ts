import type { H3Event } from 'h3'
import { getCookie, getMethod } from 'h3'
import { isExplicitDevMode } from './devMode'
import { requestSession } from './requestSession'
import { readSessionCookie } from './sessionCookie'
import { STUDIO_COOKIE_NAME } from './studioWriteGuard'
import { isTrustedProxyAddress } from './terminalCertAuth'

/**
 * Cross-site request protection for the BFF's own routes: the rule of the backend's `CrossSiteRequestGuard`
 * (src/backend/Heimdall.Backend.Api/Security/CrossSiteRequestGuard.cs), applied by Nitro, because a BFF route calls
 * the backend with the session's bearer token (or the BFF's service key), which that guard exempts. Without this, a
 * BFF write route was protected from other sites by SameSite=Lax alone, which a page on a sibling host of the same
 * site passes (security review r8 C2). Applied by server/middleware/04.crossSiteRequestGuard.ts.
 *
 * Which requests: unsafe methods (anything but GET, HEAD, OPTIONS, TRACE) to `/api/**` and `/admin/studio/**`
 * that rely on a credential the browser adds by itself:
 * - the Better-Auth session cookie (either name) or Identity Studio's cookie: the session-cookie rule;
 * - dev builds with dev features on: a request without a session that resolves runs as the BFF's synthetic dev
 *   administrator (`getAuthenticatedUser`), which needs no credential at all: the dev-administrator rule.
 * Requests that authenticate otherwise carry neither (a kiosk token or certificate, an automation key, a webhook
 * signature, a bearer token a page cannot add) and are not guarded. Routes with their own check are exempt
 * ({@link CROSS_SITE_EXEMPT_ROUTES}).
 *
 * Rule (the backend's `Decide`):
 * - session cookie: accepted with `Sec-Fetch-Site: same-origin`, or when `Origin` (without one, the origin of
 *   `Referer`) is the app's own origin or an allowed origin ({@link allowedBrowserOrigins}). `Origin: null`, a
 *   non-http(s) `Referer` and a request with none of these headers are refused (fail closed: every current browser
 *   sends `Origin` on a POST);
 * - dev administrator: a request with no browser header at all (curl, tests, the e2e setup) passes; otherwise only
 *   an `Origin` (else `Referer`) on the allowed list counts. `same-origin` and the own origin do not, because DNS
 *   rebinding makes a hostile page "same origin" with a server that needs no credential.
 *
 * The own origin is the scheme and `Host` of the connection the BFF accepted, or the right-most
 * `X-Forwarded-Proto` / `X-Forwarded-Host` values when the peer is a trusted reverse proxy
 * (`HEIMDALL_TRUSTED_PROXIES`, the list the client-certificate header is trusted from). A client's own
 * `X-Forwarded-Host` is never believed.
 */

/** Routes under the guarded prefixes that check cross-site requests themselves or take no cookie, with the reason. */
export const CROSS_SITE_EXEMPT_ROUTES: ReadonlyArray<{ prefix: string; except?: string[]; reason: string }> = [
  {
    prefix: '/api/auth',
    except: ['/api/auth/sso'],
    reason: 'Better-Auth\'s own `originCheckMiddleware` refuses a non-GET request that carries cookies unless its `Origin` (else `Referer`) is a trusted origin (`BETTER_AUTH_URL`), and validates the callback URLs. The SSO routes under `/api/auth/sso` are Heimdall\'s, not Better-Auth\'s, and stay guarded.'
  },
  { prefix: '/api/v1', reason: 'The backend\'s API: the pass-through forwards the cookie and the browser headers, and the backend\'s `CrossSiteRequestGuard` applies this rule itself; the BFF routes under it (automation, PKI) take no cookie.' },
  { prefix: '/api/integrations/task-trackers/webhooks', reason: 'Signed webhook deliveries from task trackers, relayed without any caller credential (cookies are stripped).' }
]

/** The dev servers' origins, allowed only in dev builds with dev features on (the backend's `BrowserOrigins.DevOrigins`). */
export const DEV_BROWSER_ORIGINS = ['http://localhost:3000', 'http://127.0.0.1:3000'] as const

const SAFE_METHODS = new Set(['GET', 'HEAD', 'OPTIONS', 'TRACE'])

/** How a request is authenticated, as far as cross-site requests are concerned. */
export type AmbientCredential = 'none' | 'session-cookie' | 'dev-administrator'

/** The request headers {@link crossSiteRefusal} reads. */
export interface BrowserHeaders {
  secFetchSite?: string | null
  origin?: string | null
  referer?: string | null
}

/** True for methods that may change state. */
export function isUnsafeMethod(method: string): boolean {
  return !SAFE_METHODS.has(method.toUpperCase())
}

/** True when the path (as routed, server/utils/requestPath.ts) is under a guarded prefix and not exempt. */
export function isCrossSiteGuardedPath(path: string): boolean {
  const p = path.toLowerCase()
  const under = (prefix: string) => p === prefix || p.startsWith(`${prefix}/`)
  if (!under('/api') && !under('/admin/studio')) return false
  return !CROSS_SITE_EXEMPT_ROUTES.some(r => under(r.prefix) && !(r.except ?? []).some(under))
}

/** The origin (`scheme://host[:port]`) of an absolute http(s) URL, or null (also for `null` and garbage). */
export function originOf(value: string | null | undefined): string | null {
  if (!value?.trim()) return null
  try {
    const url = new URL(value.trim())
    return url.protocol === 'http:' || url.protocol === 'https:' ? url.origin : null
  } catch {
    return null
  }
}

/** True when both name the same http(s) origin (scheme, host case-insensitively, port; default ports either way). */
export function sameOrigin(a: string | null | undefined, b: string | null | undefined): boolean {
  const x = originOf(a)
  return x !== null && x === originOf(b)
}

/**
 * Origins other than the app's own that may send unsafe cookie requests: `BETTER_AUTH_URL` (the public origin
 * Better-Auth issues cookies for), `ALLOWED_ORIGINS` when set on the frontend too (the backend's CORS list, comma or
 * semicolon separated) and, in dev builds with dev features on, {@link DEV_BROWSER_ORIGINS}.
 */
export function allowedBrowserOrigins(): string[] {
  const origins = [process.env.BETTER_AUTH_URL, ...(process.env.ALLOWED_ORIGINS ?? '').split(/[,;]/)]
  if (__HEIMDALL_DEV__ && isExplicitDevMode()) origins.push(...DEV_BROWSER_ORIGINS)
  return origins.map(originOf).filter((o): o is string => o !== null)
}

function lastValue(header: string | string[] | undefined): string | undefined {
  const raw = Array.isArray(header) ? header.join(',') : header ?? ''
  return raw.split(',').map(v => v.trim()).filter(Boolean).pop()
}

/**
 * The scheme and host the browser addressed: those of the connection the BFF accepted, or the right-most
 * `X-Forwarded-Proto` / `X-Forwarded-Host` when the peer is a trusted proxy (`HEIMDALL_TRUSTED_PROXIES`). A forwarded
 * scheme other than `http` / `https` is ignored. Used by the BFF's own guard and by the `/api/v1` / `/hubs`
 * pass-through, so the backend's guard compares with the same origin (security review r9 P2).
 */
export function requestOrigin(event: H3Event): { scheme: 'http' | 'https'; host: string } {
  const req = event.node.req
  let scheme: 'http' | 'https' = (req.socket as { encrypted?: boolean } | undefined)?.encrypted ? 'https' : 'http'
  let host = lastValue(req.headers.host) ?? ''
  if (isTrustedProxyAddress(req.socket?.remoteAddress)) {
    const forwarded = lastValue(req.headers['x-forwarded-proto'])?.toLowerCase()
    if (forwarded === 'http' || forwarded === 'https') scheme = forwarded
    host = lastValue(req.headers['x-forwarded-host']) ?? host
  }
  return { scheme, host }
}

/** The app's own origin as the browser addressed it (forwarded values only from a trusted proxy, right-most). */
export function ownOrigin(event: H3Event): string {
  const { scheme, host } = requestOrigin(event)
  return `${scheme}://${host}`
}

/** Strips control characters and bounds the length of a header value quoted in a refusal. */
function printable(value: string): string {
  // eslint-disable-next-line no-control-regex
  return value.replace(/[\u0000-\u001f\u007f]/g, '').slice(0, 200)
}

/** Null when the unsafe request may proceed, otherwise why it is refused (the backend's `Decide`). */
export function crossSiteRefusal(headers: BrowserHeaders, credential: AmbientCredential, own: string, allowed: readonly string[]): string | null {
  if (credential === 'none') return null
  const fetchSite = headers.secFetchSite?.trim() ?? ''
  const originHeader = headers.origin?.trim() ?? ''
  const referer = headers.referer?.trim() ?? ''
  const isAllowed = (origin: string) => allowed.some(a => sameOrigin(a, origin))

  if (credential === 'dev-administrator') {
    if (!fetchSite && !originHeader && !referer) return null
    const browserOrigin = originHeader || originOf(referer)
    return browserOrigin && isAllowed(browserOrigin)
      ? null
      : `the anonymous dev administrator is served to browsers only from the allowed origins, not ${printable(browserOrigin || '(none)')}`
  }

  if (fetchSite.toLowerCase() === 'same-origin') return null
  const origin = originHeader || originOf(referer)
  if (!origin) {
    return referer ? 'the Referer is not an http(s) URL and there is no Origin' : 'no Origin, Referer or Sec-Fetch-Site: same-origin header'
  }
  if (sameOrigin(origin, own) || isAllowed(origin)) return null
  return `origin ${printable(origin)} is neither this server's (${printable(own)}) nor an allowed origin`
}

/**
 * Which ambient credential the request relies on. A session cookie (or Studio's) makes it a cookie request. In dev
 * builds with dev features on, a request on `/api` whose session does not resolve (no cookie, or a forged or
 * expired one) runs as the synthetic dev administrator, so it gets that rule, as in the backend (review r8 C1).
 */
export async function ambientCredential(event: H3Event, path: string): Promise<AmbientCredential> {
  const cookie = Boolean(readSessionCookie(event) || getCookie(event, STUDIO_COOKIE_NAME))
  if (__HEIMDALL_DEV__ && isExplicitDevMode() && path.toLowerCase().startsWith('/api/')) {
    if (!await requestSession(event)) return 'dev-administrator'
  }
  return cookie ? 'session-cookie' : 'none'
}

/** Null when the request may proceed, otherwise why it is refused. */
export async function crossSiteRequestRefusal(event: H3Event, path: string): Promise<string | null> {
  if (!isUnsafeMethod(getMethod(event)) || !isCrossSiteGuardedPath(path)) return null
  const credential = await ambientCredential(event, path)
  if (credential === 'none') return null
  const h = event.node.req.headers
  const one = (v: string | string[] | undefined) => (Array.isArray(v) ? v[0] : v) ?? null
  return crossSiteRefusal(
    { secFetchSite: one(h['sec-fetch-site']), origin: one(h.origin), referer: one(h.referer) },
    credential,
    ownOrigin(event),
    allowedBrowserOrigins()
  )
}
