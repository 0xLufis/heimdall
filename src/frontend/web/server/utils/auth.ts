import { betterAuth } from 'better-auth'
import { drizzleAdapter } from 'better-auth/adapters/drizzle'
import { admin, username, organization, multiSession } from 'better-auth/plugins'
import { useDb } from './db' // your drizzle instance
import * as hbSchema from '../database/drizzle/schema'
import { createDrizzleEventsProvider } from './studioEventsProvider'
import { getPlantUsers } from './datasetLoader'
import { syncUserSecurityGroupsToOrganizations } from './securityGroupOrgSync'
import { adminCreatedUserMembership, adminEscalationGuard } from './adminGuard'
import { createdByInvitation, gateAccountCreation, redeemInvitationFor } from './invitationStore'
import { isExplicitDevMode, isSsoSimulationEnabled } from './devMode'
import { getCurrentAuthContext } from '@better-auth/core/context'
import { applyDirectoryMemberships, directoryGroupsFromProfile, directoryProvisioningOf, rememberDirectoryGroups } from './directoryRoleMapping'
import { isSingleTenantDirectory } from './invitationRules'
import { productionAuthSecretProblem, productionAuthUrlProblem, productionTrustedOriginsProblem } from './authSecret'
import { ssoSimulation } from '../dev/ssoSimulationPlugin'
import { evictBackendSessionCache, evictBackendSessionCacheForUser, resolveDefaultOrganizationId } from './sessionSync'
import { DEFAULT_ROLE, USER_ADMIN_ROLES, canManageOrganizations } from '../../shared/roles'
import { adminPluginRoles } from '../../app/utils/adminPluginRoles'

export function getAzureSsoConfig() {
  const clientId = process.env.AZURE_AD_CLIENT_ID
      || process.env.MICROSOFT_ENTRA_ID_CLIENT_ID
      || process.env.AZURE_CLIENT_ID
  const clientSecret = process.env.AZURE_AD_CLIENT_SECRET
      || process.env.MICROSOFT_ENTRA_ID_CLIENT_SECRET
      || process.env.AZURE_CLIENT_SECRET
  const tenantId = process.env.AZURE_AD_TENANT_ID
      || process.env.MICROSOFT_ENTRA_ID_TENANT_ID
      || process.env.AZURE_TENANT_ID
      || '00000000-de70-4e1d-8000-00000000c0de' // fictitious demo tenant; set AZURE_AD_TENANT_ID for real SSO

  const isConfigured = !!(clientId && clientSecret)

  return {
    clientId,
    clientSecret,
    tenantId,
    isConfigured
  }
}

const socialProvidersConfig: Record<string, any> = {}

if (process.env.GITHUB_CLIENT_ID && process.env.GITHUB_CLIENT_SECRET) {
  socialProvidersConfig.github = {
    clientId: process.env.GITHUB_CLIENT_ID,
    clientSecret: process.env.GITHUB_CLIENT_SECRET
  }
}
if (process.env.GOOGLE_CLIENT_ID && process.env.GOOGLE_CLIENT_SECRET) {
  socialProvidersConfig.google = {
    clientId: process.env.GOOGLE_CLIENT_ID,
    clientSecret: process.env.GOOGLE_CLIENT_SECRET
  }
}

const azureConfig = getAzureSsoConfig()
if (azureConfig.isConfigured) {
  socialProvidersConfig.microsoft = {
    clientId: azureConfig.clientId!,
    clientSecret: azureConfig.clientSecret!,
    tenantId: azureConfig.tenantId,
    scope: ['openid', 'profile', 'email', 'User.Read', 'offline_access'],
    // The profile is the ID token Entra ID issued for this sign-in. Its `groups` claim is kept for
    // the account-creation gate (invitationStore.ts), which maps it to a role when the directory
    // tenant is what admits the account. Nothing is returned: no profile field becomes a user field.
    mapProfileToUser: async (profile: unknown) => {
      if (!isSingleTenantDirectory(azureConfig.tenantId)) return {}
      const groups = directoryGroupsFromProfile(profile, azureConfig.tenantId)
      if (groups.length) rememberDirectoryGroups(await getCurrentAuthContext().catch(() => null), groups)
      return {}
    }
  }
}

const isProduction = process.env.NODE_ENV === 'production'
const rawAuthSecret = process.env.BETTER_AUTH_SECRET

if (isProduction) {
  const problem = productionAuthSecretProblem(rawAuthSecret)
  if (problem) {
    throw new Error(`CRITICAL SECURITY CONFIGURATION ERROR: ${problem}. BETTER_AUTH_SECRET must be configured via environment variables in production and cannot match a default development or example key.`)
  }
}

// The public origin (security review r9 S1): Better-Auth trusts only this origin for cookie requests, sets the
// `__Secure-` session cookie only for an https URL, and builds the SSO redirect URIs from it.
if (isProduction) {
  const problem = productionAuthUrlProblem(process.env.BETTER_AUTH_URL)
  if (problem) {
    throw new Error(`CRITICAL SECURITY CONFIGURATION ERROR: ${problem}. Set BETTER_AUTH_URL to the public origin of the web app (e.g. https://heimdall.plant.example).`)
  }
  const originsProblem = productionTrustedOriginsProblem(process.env.BETTER_AUTH_TRUSTED_ORIGINS)
  if (originsProblem) throw new Error(`CRITICAL SECURITY CONFIGURATION ERROR: ${originsProblem}.`)
}

const authSecret = rawAuthSecret || 'heimdall-default-dev-secret-key-32-chars-min-security'

export const auth = betterAuth({
  secret: authSecret,
  baseURL: process.env.BETTER_AUTH_URL || 'http://localhost:3000',
  // Besides baseURL (always trusted) and BETTER_AUTH_TRUSTED_ORIGINS (Better-Auth reads it itself): the local dev
  // servers outside production. Better-Auth 1.7 has no `security.allowedOrigins` option; the list that stood here
  // under that name was never read.
  trustedOrigins: isProduction
    ? []
    : ['http://localhost:3000', 'http://127.0.0.1:3000', 'http://localhost:5099', 'http://127.0.0.1:5099'],
  database: drizzleAdapter(useDb(), {
    provider: 'pg',
    schema: hbSchema
  }),
  hooks: {
    // Stops user administrators from escalating through /api/auth/admin/*, and requires the
    // OrganizationManagement right for the organization plugin's mutations (see adminGuard.ts).
    before: adminEscalationGuard,
    // An account an engineering administrator creates joins their active organisation (adminGuard.ts rule 5).
    after: adminCreatedUserMembership
  },
  databaseHooks: {
    session: {
      create: {
        // Start every session in one of the user's organizations. Better-Auth leaves
        // activeOrganizationId empty until the client calls organization.setActive (which the
        // UI never does), so the backend issued no OrgId claim and non-administrators saw no
        // tenant-owned data after a normal sign-in.
        before: async (session, ctx) => {
          // A sign-up by invitation: the membership it names must exist before the session
          // picks its organization (the user row's own `after` hook runs later than this).
          await redeemInvitationFor(session.userId, ctx as any).catch((e) => {
            console.error('[Auth Event Hook] Redeeming the invitation failed:', e)
          })
          // A directory account: the organisations its groups map to, likewise.
          await applyDirectoryMemberships(session.userId, ctx as any).catch((e) => {
            console.error('[Auth Event Hook] Adding the mapped organisations failed:', e)
          })
          if ((session as any).activeOrganizationId) return
          const activeOrganizationId = await resolveDefaultOrganizationId(session.userId)
          if (!activeOrganizationId) return
          return { data: { ...session, activeOrganizationId } }
        },
        after: async (session) => {
          try {
            const provider = createDrizzleEventsProvider()
            await provider.ingest({
              id: crypto.randomUUID(),
              type: 'session.created',
              timestamp: new Date(),
              status: 'success',
              userId: session.userId,
              sessionId: session.id,
              source: 'app',
              display: {
                message: `Session established for user (${session.userId})`,
                severity: 'info'
              }
            })
          } catch (e) {
            console.error('[Auth Event Hook] Session create hook error:', e)
          }
        }
      },
      // The backend caches role and active organization per session token: tell it when a
      // session changes (organization switch) or disappears (sign-out, revocation, ban).
      update: {
        after: async (session) => {
          await evictBackendSessionCache([(session as any)?.token])
        }
      },
      delete: {
        after: async (session) => {
          await evictBackendSessionCache([(session as any)?.token])
        }
      }
    },
    user: {
      // Role, ban or profile change: every session of that user must be re-read by the backend.
      update: {
        after: async (user) => {
          await evictBackendSessionCacheForUser((user as any)?.id)
        }
      },
      create: {
        // Accounts exist by invitation only: sign-up needs the link token of a pending invitation
        // for that address, single sign-on needs the organisation's own directory tenant or an
        // invitation, and nothing else creates one (server/utils/invitationRules.ts).
        before: async (user, ctx) => gateAccountCreation(user as any, ctx as any) as any,
        after: async (user, ctx) => {
          try {
            const invited = createdByInvitation(ctx as any)
            await redeemInvitationFor(user.id, ctx as any)
            await applyDirectoryMemberships(user.id, ctx as any)
            // The role was decided before the row was written (gateAccountCreation): the
            // invitation's, the one the directory groups of the sign-in map to, or `user`.
            const assignedRole = (user as any).role || DEFAULT_ROLE
            const directory = directoryProvisioningOf(ctx as any)

            // Development builds with dev features on: an account whose address is in the
            // simulated plant directory (fixtures) joins that user's mapped organisations. An
            // invited account gets nothing from it; production never reads the fixture.
            if (!invited && isExplicitDevMode()) {
              const matchedDirUser = getPlantUsers().find(u => u.email.toLowerCase() === (user.email || '').toLowerCase())
              if (matchedDirUser?.securityGroupIds?.length) {
                await syncUserSecurityGroupsToOrganizations(user.id, matchedDirUser.securityGroupIds).catch(() => {})
              }
            }

            const provider = createDrizzleEventsProvider()
            await provider.ingest({
              id: crypto.randomUUID(),
              type: 'user.joined',
              timestamp: new Date(),
              status: 'success',
              userId: user.id,
              metadata: {
                email: user.email, name: user.name, role: assignedRole, ssoProvider: 'microsoft-entra-id',
                ...(directory ? { directoryGroups: directory.matchedGroups, directoryOrganizations: directory.organizationIds } : {})
              },
              source: 'app',
              display: {
                message: `Identity enrolled: ${user.email} (${assignedRole})`,
                severity: 'success'
              }
            })
          } catch (e) {
            console.error('[Auth Event Hook] User create hook error:', e)
          }
        }
      }
    }
  },
  user: {
    additionalFields: {
      // Assigned by administrators (admin plugin set-role, guarded by adminGuard.ts), the invitation
      // an account is created from, or the directory group mapping at a directory account's first
      // sign-in (directoryRoleMapping.ts); never an input of
      // sign-up / update-user (the admin plugin's own
      // `role` field is `input: false` too - this keeps the declared type in line with it).
      role: { type: 'string', required: false, input: false },
      // Explicit per-user grants (comma-separated, e.g. "organizations.manage"). Never an input of
      // sign-up / update-user; changed through PUT /api/users/:id/permissions.
      permissions: { type: 'string', required: false, input: false }
    }
  },
  plugins: [
    admin({
      adminRoles: [...USER_ADMIN_ROLES],
      defaultRole: DEFAULT_ROLE,
      roles: adminPluginRoles
    }),
    username(),
    organization({
      // Organizations are tenant boundaries: only holders of the OrganizationManagement right
      // (Heimdall admins, middle managers and up, or the explicit grant) create them. Better-Auth's
      // default lets any signed-in user. The UI creates through POST /api/organizations.
      allowUserToCreateOrganization: user => canManageOrganizations((user as any).role, (user as any).permissions),
      organizationHooks: {
        // Membership decides whether the backend honours a session's active organization.
        afterAddMember: async ({ member }) => { await evictBackendSessionCacheForUser(member?.userId) },
        afterRemoveMember: async ({ member }) => { await evictBackendSessionCacheForUser(member?.userId) },
        afterUpdateMemberRole: async ({ member }) => { await evictBackendSessionCacheForUser(member?.userId) }
      }
    }),
    multiSession(),
    // Development-only: real, signed sessions for the Azure SSO simulation (dev builds only, never
    // in production; `__HEIMDALL_DEV__` drops the plugin from production bundles).
    ...(__HEIMDALL_DEV__ && isSsoSimulationEnabled() ? [ssoSimulation()] : [])
  ],
  // Answered whether a user name is taken, to anybody and unused by the app (security review r10 B-4).
  disabledPaths: ['/is-username-available'],
  emailAndPassword: {
    // Password sign-in. Sign-up stays enabled as the endpoint invited people register through; the
    // `user.create.before` hook above refuses every sign-up without a valid invitation token.
    enabled: true
  },
  ...(Object.keys(socialProvidersConfig).length > 0 ? { socialProviders: socialProvidersConfig } : {})
})
