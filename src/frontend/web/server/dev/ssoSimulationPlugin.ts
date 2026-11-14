import type { BetterAuthPlugin } from 'better-auth'
import { APIError, createAuthEndpoint } from 'better-auth/api'
import { setSessionCookie } from 'better-auth/cookies'
import * as z from 'zod'
import { isSsoSimulationEnabled } from '../utils/devMode'

/**
 * Development-only Better-Auth plugin behind `/api/auth/sso/simulate` (the "Plant Directory SSO
 * (Sandbox)" button).
 *
 * The simulation used to insert a bare `sso_...` row into `auth.session` and set an unsigned cookie.
 * Better-Auth did not recognise it, so `/api/auth/admin/*` (role change, suspend, sessions) answered
 * 401 and sign-out could not end it. This endpoint creates the session through Better-Auth itself:
 * the session hooks run (default organisation, audit event), and the cookie is the regular signed
 * `better-auth.session_token`, so every Better-Auth endpoint - sign-out included - treats it like a
 * password sign-in.
 *
 * The endpoint is server-only (`SERVER_ONLY`: Better-Auth's router does not expose it over HTTP);
 * the BFF route calls it through `auth.api` after provisioning the simulated user. It refuses to run
 * unless the simulation is enabled ({@link isSsoSimulationEnabled}: never under
 * NODE_ENV=production), and `auth.ts` registers the plugin only in that case.
 */
export const ssoSimulation = () => ({
  id: 'heimdall-sso-simulation',
  endpoints: {
    createSimulatedSsoSession: createAuthEndpoint('/sso-simulation/session', {
      method: 'POST',
      body: z.object({
        userId: z.string().min(1),
        activeOrganizationId: z.string().min(1).optional()
      }),
      metadata: { SERVER_ONLY: true }
    }, async (ctx) => {
      if (!isSsoSimulationEnabled()) {
        throw new APIError('FORBIDDEN', { message: 'Azure SSO simulation is disabled.' })
      }
      const user = await ctx.context.internalAdapter.findUserById(ctx.body.userId)
      if (!user) throw new APIError('NOT_FOUND', { message: 'Simulated user not found.' })
      if ((user as { banned?: boolean | null }).banned) {
        throw new APIError('FORBIDDEN', { message: 'This account is suspended.' })
      }

      const session = await ctx.context.internalAdapter.createSession(user.id, false, {
        ...(ctx.body.activeOrganizationId ? { activeOrganizationId: ctx.body.activeOrganizationId } : {}),
        ipAddress: '127.0.0.1 (Azure SSO Simulation)',
        userAgent: 'Microsoft-Entra-ID-SSO-Simulation'
      })
      if (!session) throw new APIError('INTERNAL_SERVER_ERROR', { message: 'Could not create the session.' })

      await setSessionCookie(ctx, { session, user })
      return ctx.json({ token: session.token, expiresAt: session.expiresAt })
    })
  }
}) satisfies BetterAuthPlugin
