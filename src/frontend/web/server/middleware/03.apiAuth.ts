import { defineEventHandler, getRequestURL } from 'h3'
import { getAuthenticatedUser } from '~~/server/utils/authHelper'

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
  { prefix: '/api/v1/automation', reason: 'Outside-IT automation: the BFF forwards the presented automation API key to the backend, which authenticates it (server/utils/securityGroupBackend.ts).' },
  { prefix: '/api/v1/certificatemanagement/crl', exact: true, reason: 'Heimdall CA revocation list: public signed data that certificates name as their CRL distribution point (HEIMDALL_PKI_PUBLIC_URL); forwarded without caller credentials (server/utils/pkiPublicProxy.ts).' },
  { prefix: '/api/integrations/task-trackers/webhooks', reason: 'Task tracker status webhooks (Jira, generic): authenticated by the connection\'s shared secret (HMAC signature or token) in the backend; forwarded without session credentials (server/api/integrations/task-trackers/webhooks/[id].post.ts).' },
  { prefix: '/api/v1/certificatemanagement/ocsp', reason: 'Heimdall CA OCSP responder (POST and GET /ocsp/<request>): relying parties ask anonymously by RFC 6960; forwarded without caller credentials (server/utils/pkiPublicProxy.ts).' },
  // Dev builds only (`__HEIMDALL_DEV__`): a production build has neither the routes nor these exceptions.
  ...(__HEIMDALL_DEV__
    ? [
        { prefix: '/api/dev', reason: 'Development bootstrap (seed admin) before any account exists; 403 unless dev features are on.' },
        { prefix: '/api/ad-mock', reason: 'Development Active Directory mock; 403 unless dev features are on.' }
      ]
    : [])
]

/** True when the path is one of the {@link PUBLIC_API_ROUTES} (case-insensitive, trailing slash ignored). */
export function isPublicApiPath(pathname: string): boolean {
  const p = pathname.toLowerCase().replace(/\/+$/, '')
  return PUBLIC_API_ROUTES.some(r => p === r.prefix || (!r.exact && p.startsWith(`${r.prefix}/`)))
}

/** True for BFF API paths (`/api` and below). */
export function isApiPath(pathname: string): boolean {
  const p = pathname.toLowerCase()
  return p === '/api' || p.startsWith('/api/')
}

export default defineEventHandler(async (event) => {
  const pathname = getRequestURL(event).pathname
  if (!isApiPath(pathname) || isPublicApiPath(pathname)) return
  const user = await getAuthenticatedUser(event, true)
  // Later lookups in the same request (requireUser / requirePolicy) reuse the resolved user.
  const context = event.context as { auth?: { user?: unknown } }
  context.auth = { ...context.auth, user }
})
