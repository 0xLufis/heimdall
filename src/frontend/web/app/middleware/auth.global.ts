import { authClient } from '~/utils/auth-client'
import type { AuthSessionState, AuthSessionUser } from '~/composables/useAuthSession'
import { INVITATION_QUERY_PARAM } from '~/utils/invitations'
import { classifySessionCheck, SESSION_CHECK_FAILED_STATUS, type GetSessionResult, type SessionCheck } from '~/utils/sessionCheck'

/**
 * Route guard. The app renders in the browser only (`ssr: false`), so this always runs client-side: the first
 * navigation validates the session with the BFF (`GET /api/auth/get-session`, which reads the session row),
 * not just the presence of a cookie, and keeps the result in `auth_user_session` for later navigations.
 *
 * - signed in: dashboard routes pass, `/auth/login` and `/auth/signup` go to the dashboard, except an invitation
 *   link (`/auth/signup?invitation=...`), where an existing account accepts the invitation;
 * - signed out (no session, an expired or revoked one): dashboard routes go to the login page;
 * - the check failed (the BFF or its database answered 5xx, or nothing answered): a dashboard route stops with
 *   a 503 error page that offers a retry (app/error.vue) instead of a redirect that would read as a sign-out.
 *   Other routes (the landing and sign-in pages, the kiosk) load as for a signed-out visitor.
 */
export default defineNuxtRouteMiddleware(async (to) => {
  const authSession = useState<AuthSessionState | null>('auth_user_session', () => null)
  const isAuthPage = to.path === '/auth/login' || to.path === '/auth/signup'
  const isDashboard = to.path.startsWith('/dashboard')

  // E2E / mock bypass: skips only this guard (API calls still need a real session in the BFF). Dev builds
  // (`__HEIMDALL_DEV__`) with dev features enabled only.
  const devBypassAllowed = __HEIMDALL_DEV__ && useRuntimeConfig().public.enableDevFeatures === true
  if (devBypassAllowed) {
    const testCookie = useCookie('heimdall_test_session')
    const isClientBypass = typeof window !== 'undefined' && window.location.search.includes('mock_auth=true')
    if (testCookie.value === 'true' || to.query.mock_auth === 'true' || isClientBypass) {
      authSession.value = { authenticated: true }
      if (isAuthPage || isDashboard) return
    }
  }

  if (!authSession.value?.authenticated) {
    let check: SessionCheck<AuthSessionUser>
    try {
      check = classifySessionCheck(await authClient.getSession() as GetSessionResult<AuthSessionUser>)
    } catch (thrown) {
      check = classifySessionCheck<AuthSessionUser>(undefined, thrown)
    }
    if (check.kind === 'failed' && isDashboard) {
      return abortNavigation(createError({
        statusCode: SESSION_CHECK_FAILED_STATUS,
        statusMessage: 'Session check failed',
        message: 'Heimdall could not check your session: the sign-in service did not answer. Try again in a moment.',
        fatal: true
      }))
    }
    if (check.kind === 'signed-in') {
      authSession.value = { authenticated: true, user: check.user }
    }
  }

  const isAuthenticated = authSession.value?.authenticated === true
  if (isDashboard && !isAuthenticated) return navigateTo('/auth/login')
  const isInvitationLink = to.path === '/auth/signup' && !!to.query[INVITATION_QUERY_PARAM]
  if (isAuthPage && isAuthenticated && !isInvitationLink) return navigateTo('/dashboard')
})
