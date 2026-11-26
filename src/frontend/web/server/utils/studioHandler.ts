import { createError, defineEventHandler, parseCookies, readBody, getRequestHeaders, sendRedirect, type H3Event } from 'h3'
import { betterAuthStudio } from 'better-auth-studio/nuxt'
import studioConfig from '../../studio.config'
import {
  authorizeStudioRequest,
  decryptStudioSession,
  encryptStudioSession,
  loadStudioCaller,
  scrubStudioSecrets,
  STUDIO_COOKIE_LIFETIME_MS,
  STUDIO_COOKIE_NAME,
  studioBanTarget,
  type StudioAppCaller
} from './studioWriteGuard'
import { requestSession } from './requestSession'
import { trustedClientAddress } from './forwardedFor'
import { revokeAllSessionsOfUser } from './sessionSync'

const STUDIO_BASE_PATH = studioConfig.basePath || '/admin/studio'

/** Where a browser without a Heimdall session is sent: the app's own sign-in (rate limit, ban check, MFA). */
const APP_SIGN_IN_PATH = '/auth/login'

/** Client-address headers better-auth-studio reads for `STUDIO_ALLOWED_IPS` (utils/access-rules.js). */
const STUDIO_ADDRESS_HEADERS = ['x-forwarded-for', 'cf-connecting-ip', 'x-real-ip', 'x-client-ip', 'true-client-ip', 'forwarded']

/** The secret better-auth-studio encrypts its session cookie with (its getSessionSecret order). */
function studioSessionSecret(): string {
  return (studioConfig.access as { secret?: string } | undefined)?.secret
    || (studioConfig.auth as any)?.options?.secret
    || process.env.BETTER_AUTH_SECRET
    || 'studio-default-secret'
}

/** Request path relative to the Studio mount, without the query string. */
function studioRelativePath(event: H3Event): string {
  const path = (event.path || '/').split('?')[0] || '/'
  return path.startsWith(STUDIO_BASE_PATH) ? path.slice(STUDIO_BASE_PATH.length) || '/' : path
}

/** better-auth-studio's own test for "a browser navigation" (core/handler.js): anything else is an API call. */
function wantsHtml(headers: Record<string, string | undefined>): boolean {
  const accept = headers.accept || ''
  return accept.includes('text/html') && !accept.includes('application/json') && accept !== '*/*'
}

/** The Heimdall user of the request's own session (cookie), read fresh from the database; `null` without one. */
async function studioCaller(event: H3Event): Promise<StudioAppCaller | null> {
  const session = await requestSession(event)
  return loadStudioCaller(session?.user?.id)
}

function studioCookieHeader(value: string): string {
  const secure = process.env.NODE_ENV === 'production' ? '; Secure' : ''
  return `${STUDIO_COOKIE_NAME}=${value}; HttpOnly${secure}; SameSite=Lax; Max-Age=${Math.floor(STUDIO_COOKIE_LIFETIME_MS / 1000)}; Path=/`
}

/** Replaces (or adds) Studio's cookie in a `Cookie` request header. */
function withStudioCookie(cookieHeader: string | undefined, value: string): string {
  const others = (cookieHeader ?? '').split(';').map(c => c.trim()).filter(c => c && !c.startsWith(`${STUDIO_COOKIE_NAME}=`))
  return [...others, `${STUDIO_COOKIE_NAME}=${value}`].join('; ')
}

/** Every Studio API answer leaves without secrets (studioWriteGuard.ts `scrubStudioSecrets`) and uncached. */
async function scrubbedResponse(response: Response): Promise<Response> {
  if (!(response.headers.get('content-type') ?? '').includes('application/json')) return response
  const text = await response.text()
  let body = text
  try {
    body = JSON.stringify(scrubStudioSecrets(JSON.parse(text)))
  } catch {
    // Not JSON after all: pass the text on unchanged.
  }
  const headers = new Headers(response.headers)
  headers.delete('content-length')
  headers.set('Cache-Control', 'no-store')
  return new Response(body, { status: response.status, statusText: response.statusText, headers })
}

const underlyingHandler = betterAuthStudio(studioConfig)

export const handleStudioEvent = async (event: H3Event) => {
  // Ensure globalThis.readBody is available as expected by better-auth-studio nuxt adapter
  if (typeof (globalThis as any).readBody !== 'function') {
    (globalThis as any).readBody = readBody
  }

  // better-auth-studio's nuxt adapter runs Object.entries(event.headers).
  // Because H3Event.headers is a Web Headers instance whose properties are not own-enumerable,
  // Object.entries returns []. We override event.headers with a plain record so Object.entries works.
  const plainHeaders: Record<string, string | undefined> = getRequestHeaders(event)
  // Read before the headers are replaced below.
  const studioCookie = event.node?.req?.headers ? parseCookies(event)[STUDIO_COOKIE_NAME] : undefined
  const caller = await studioCaller(event)
  // STUDIO_ALLOWED_IPS is matched on the client address: the socket peer, or the client a trusted proxy
  // (HEIMDALL_TRUSTED_PROXIES) names; never a header value the client chose (security review r10 E1).
  for (const header of STUDIO_ADDRESS_HEADERS) delete plainHeaders[header]
  const client = trustedClientAddress(event)
  if (client) plainHeaders['x-forwarded-for'] = client
  try {
    Object.defineProperty(event, 'headers', {
      value: plainHeaders,
      configurable: true,
      writable: true,
      enumerable: true
    })
  } catch {
    (event as any).headers = plainHeaders
  }

  // Pre-parse body for mutation methods so convertNuxtToUniversal can read it
  if (['POST', 'PUT', 'PATCH', 'DELETE'].includes(event.method)) {
    if ((event as any).body === undefined) {
      try {
        (event as any).body = await readBody(event)
      } catch (err) {
        // A body over the route limit (05.requestBodyLimit) is refused; an empty or non-JSON one is ignored.
        if ((err as { statusCode?: number })?.statusCode === 413) throw err
      }
    }
  }

  // Who may reach Studio and what Studio may write (studioWriteGuard.ts): platform administrators signed in to
  // Heimdall; writes also pass the admin-endpoint rules.
  const decision = await authorizeStudioRequest({
    method: event.method,
    path: studioRelativePath(event),
    body: (event as any).body,
    wantsHtml: wantsHtml(plainHeaders),
    caller
  })
  if (decision.status === 302) return sendRedirect(event, APP_SIGN_IN_PATH, 302)
  if (decision.status !== 200) {
    throw createError({ statusCode: decision.status, statusMessage: decision.reason })
  }

  // Studio's own API still asks for its cookie: issue it for the Heimdall caller (Studio's password sign-in is
  // closed), and never let a cookie of someone else stand in for the session.
  let issuedCookie: string | null = null
  if (caller) {
    const secret = studioSessionSecret()
    const existing = decryptStudioSession(studioCookie, secret)
    if (!existing || existing.userId !== caller.id) {
      issuedCookie = encryptStudioSession(caller, secret)
      plainHeaders.cookie = withStudioCookie(plainHeaders.cookie, issuedCookie)
    }
  }

  const response = await scrubbedResponse(await underlyingHandler(event) as Response)
  // A ban in Studio only writes the flag: end the user's sessions here (security review r10 B-2).
  const banned = studioBanTarget(event.method, studioRelativePath(event), (event as any).body, wantsHtml(plainHeaders))
  if (banned && response.ok) await revokeAllSessionsOfUser(banned)
  if (issuedCookie) response.headers.append('Set-Cookie', studioCookieHeader(issuedCookie))
  return response
}

export const createStudioRouteHandler = () => defineEventHandler(handleStudioEvent)
