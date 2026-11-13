import { type H3Event, getHeader, createError } from 'h3'
import { auth } from './auth'
import { readSessionCookie } from './sessionCookie'
import { isExplicitDevMode } from './devMode'

/**
 * The user behind the request's Better-Auth session (the development SSO simulation issues regular
 * signed Better-Auth sessions too). No synthetic fallback; `undefined` when there is no valid
 * session.
 */
export async function resolveSessionUser(event: H3Event): Promise<any | undefined> {
  const existing = (event.context as any)?.auth?.user
  if (existing) return existing

  const authHeader = getHeader(event, 'authorization')
  const cookieToken = readSessionCookie(event)
  if (!authHeader && !cookieToken) return undefined

  try {
    const sessionData = await auth.api.getSession({ headers: event.headers })
    return sessionData?.user ?? undefined
  } catch {
    return undefined
  }
}

export async function getAuthenticatedUser(event: H3Event, requireAuth = false) {
  let user = await resolveSessionUser(event)

  // Synthetic admin fallback ONLY under an explicit opt-in (HEIMDALL_ENABLE_DEV=true, set by
  // .env.dev) or Vitest. Previously any NODE_ENV other than "production" (including an unset
  // NODE_ENV) silently granted anonymous callers admin rights.
  // The identity matches the seeded `usr-admin-primary` account (admin@heimdall.dev, system_admin).
  // It used to claim the legacy `admin` role, which is not an IT / engineering administrator.
  if (!user && isExplicitDevMode()) {
    user = {
      id: 'usr-admin-primary',
      name: 'System Administrator',
      email: 'admin@heimdall.dev',
      role: 'system_admin'
    }
  }

  if (!user && requireAuth) {
    throw createError({
      statusCode: 401,
      statusMessage: 'Unauthorized: Authentication required'
    })
  }

  return user
}
