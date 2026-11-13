import { adminAc, userAc } from 'better-auth/plugins/admin/access'
import { HEIMDALL_ROLES, USER_ADMIN_ROLES } from './roles'

const userAdminRoles: readonly string[] = USER_ADMIN_ROLES

/**
 * Better-Auth admin-plugin access control for every Heimdall role (roles.ts mirrors the backend's
 * HeimdallRoles): user administrators get the plugin's admin statements, everyone else the user ones.
 * Shared by the server plugin (server/utils/auth.ts) and the client plugin (auth-client.ts), so the
 * client's `admin.setRole` accepts every Heimdall role, not only Better-Auth's `user` / `admin`.
 */
export const adminPluginRoles = Object.fromEntries(
  HEIMDALL_ROLES.map((role) => [role, userAdminRoles.includes(role) ? adminAc : userAc])
)
