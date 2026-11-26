import { defineEventHandler } from 'h3'
import { getAuthenticatedUser } from '~~/server/utils/authHelper'
import { routedPath, unsafeRoutedPathReason, withoutTrailingSlashes } from '~~/server/utils/requestPath'

/**
 * Deny by default: every BFF route under `/api/` needs a signed-in caller (401 otherwise), unless
 * it is listed here because it authenticates differently or must work before sign-in. Routes add
 * their own policy checks (`requirePolicy`) on top; this guard only makes "forgot to check" fail
 * closed. Each exception and its reason:
 */
export const PUBLIC_API_ROUTES: ReadonlyArray<{ prefix: string; exact?: boolean; reason: string }> = [
  { prefix: '/api/auth', reason: 'Better-Auth sign-in / sign-up / session endpoints and SSO status; the SSO simulation gates itself (dev only).' },
  { prefix: '/api/invitations', reason: 'Sign-up by invitation: GET /api/invitations/<token> tells the sign-up page whom an invitation link is for before an account exists; the 256-bit one-time token is the credential (server/api/invitations/[token].get.ts).' },
  { prefix: '/api/health', exact: true, reason: 'Liveness probe for the container orchestrator.' },
  { prefix: '/api/ready', exact: true, reason: 'Readiness probe for the container orchestrator.' },
  { prefix: '/api/terminal', reason: 'Station kiosk: authenticates the workstation itself (session, certificate or token; server/utils/terminalAuth.ts).' },
  { prefix: '/api/v1', reason: 'The .NET backend\'s API on the web origin: passed through with the browser\'s own credentials (server/api/v1/[...path].ts), the backend authenticates, guards (cross-site requests), gates and scopes every call itself. The BFF routes still under it authenticate differently: v1/automation forwards the presented automation API key (server/utils/securityGroupBackend.ts); v1/certificatemanagement/{crl,ocsp} is public signed PKI data relying parties fetch anonymously (server/utils/pkiPublicProxy.ts).' },
  { prefix: '/api/integrations/task-trackers/webhooks', reason: 'Task tracker status webhooks (Jira, generic): authenticated by the connection\'s shared secret (HMAC signature or token) in the backend; forwarded without session credentials (server/api/integrations/task-trackers/webhooks/[id].post.ts).' },
  // Dev builds only (`__HEIMDALL_DEV__`): a production build has neither the routes nor these exceptions.
  ...(__HEIMDALL_DEV__
    ? [
        { prefix: '/api/ad-mock', reason: 'Development Active Directory mock; 403 unless dev features are on.' }
      ]
    : [])
]

/**
 * True when the path is one of the {@link PUBLIC_API_ROUTES} (case-insensitive, trailing slash ignored). Never for a
 * path with dot segments or encoded separators (`/api/terminal/../tickets`): such a path is not public whatever
 * its prefix says (01.requestPath refuses it before this guard runs).
 */
export function isPublicApiPath(pathname: string): boolean {
  if (unsafeRoutedPathReason(pathname)) return false
  const p = withoutTrailingSlashes(pathname.toLowerCase())
  return PUBLIC_API_ROUTES.some(r => p === r.prefix || (!r.exact && p.startsWith(`${r.prefix}/`)))
}

/** True for BFF API paths (`/api` and below). */
export function isApiPath(pathname: string): boolean {
  const p = pathname.toLowerCase()
  return p === '/api' || p.startsWith('/api/')
}

// SECURITY: the decision is made on the path the router matches (server/utils/requestPath.ts; paths with dot segments
// were refused with 400 by 01.requestPath). A URL-normalised path let `/api/organizations/%2e%2e/invitations` reach
// `organizations/[id]/invitations` while this guard saw the public `/api/invitations` (security review r8 L1).
export default defineEventHandler(async (event) => {
  const pathname = routedPath(event)
  if (!isApiPath(pathname) || isPublicApiPath(pathname)) return
  const user = await getAuthenticatedUser(event, true)
  // Later lookups in the same request (requireUser / requirePolicy) reuse the resolved user.
  const context = event.context as { auth?: { user?: unknown } }
  context.auth = { ...context.auth, user }
})
