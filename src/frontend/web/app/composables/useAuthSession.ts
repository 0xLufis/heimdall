import { computed, ref, onMounted, getCurrentInstance, effectScope } from 'vue'
import { authClient } from '~/utils/auth-client'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import {
  canManageOrganizations as roleCanManageOrganizations,
  DEFAULT_ROLE,
  dedicationTierOf,
  hasPlantWideAccess,
  isOrganizationAdminRole,
  roleInTier,
  roleSatisfies,
  splitRoles,
  type DedicationTier
} from '~/utils/roles'
import {
  actsAsItAdmin,
  DEFAULT_ADMIN_ROLE_DELEGATION,
  mayAdministerUsers,
  normalizeAdminRoleDelegation,
  type AdminRoleDelegation
} from '~/utils/adminRoleDelegation'

/** A signed-in user as the shared session state (`auth_user_session`) keeps it: Better-Auth's user plus the admin plugin's role. */
export interface AuthSessionUser {
  id: string
  name?: string | null
  email?: string | null
  role?: string | null
  image?: string | null
  [key: string]: unknown
}

/** Shared session state (`useState('auth_user_session')`): set by sign-in and the route guard. */
export interface AuthSessionState {
  authenticated: boolean
  user?: AuthSessionUser
}

export interface DemoPersona {
  id: string
  name: string
  email: string
  role: 'system_admin' | 'heimdall_admin' | 'plant_director' | 'plant_engineering_manager' | 'senior_engineering_manager' | 'it_site_admin' | 'it_admin' | 'engineering_admin' | 'operative_planner' | 'manager' | 'group_leader' | 'shift_leader' | 'engineer' | 'technician' | 'admin'
  description?: string
  title?: string
  department?: string
}

/**
 * Personas of the dev persona switcher and the e2e bypass session. Compiled only into dev builds
 * (`__HEIMDALL_DEV__`; a production build has an empty list and no persona literal).
 */
export const DEMO_PERSONAS: DemoPersona[] = __HEIMDALL_DEV__ ? [
  {
    id: 'usr-sysadmin-1',
    name: 'Root System Administrator',
    email: 'sysadmin@heimdall.dev',
    role: 'system_admin',
    title: 'Root System Administrator',
    department: 'Platform Operations',
    description: 'Superuser: Complete System & God-Level Administration'
  },
  {
    id: 'usr-director-1',
    name: 'Dr. Henrik Weber (Plant Director)',
    email: 'henrik.weber@factory.corp',
    role: 'plant_director',
    title: 'Plant Director',
    department: 'Plant Management',
    description: 'Executive: Plant Data in Every Organization (Read & Write), Final Approval, Line Stop Authorization. No System Administration'
  },
  {
    id: 'usr-plant-eng-1',
    name: 'Gábor Varga (Plant Engineering Manager)',
    email: 'gabor.varga@factory.corp',
    role: 'plant_engineering_manager',
    title: 'Plant Engineering Manager',
    department: 'Plant Engineering',
    description: 'Head of Site Engineering: Oversees Controls, Robotics, SMT & Assembly'
  },
  {
    id: 'usr-senior-eng-1',
    name: 'Elena Rostova (Senior Engineering Manager)',
    email: 'elena.rostova@factory.corp',
    role: 'senior_engineering_manager',
    title: 'Senior Engineering Manager',
    department: 'Engineering Operations',
    description: 'Senior Engineering Manager: Battery Module & Pack Operations'
  },
  {
    id: 'usr-heimdall-admin-1',
    name: 'Heimdall Administrator',
    email: 'admin@heimdall.dev',
    role: 'heimdall_admin',
    title: 'Heimdall Platform Administrator',
    department: 'Platform Administration',
    description: 'Platform Admin: Studio & Tenant Governance (Pseudo-IT Admin if enabled)'
  },
  {
    id: 'usr-itadmin-1',
    name: 'IT Infrastructure Administrator',
    email: 'it.admin@heimdall.dev',
    role: 'it_admin',
    title: 'IT Infrastructure Administrator',
    department: 'Enterprise IT',
    description: 'IT Admin: Active Directory, Entra ID OU Approvals & PKI'
  },
  {
    id: 'usr-itsiteadmin-1',
    name: 'Marcus Vance (IT Site Administrator)',
    email: 'marcus.vance@factory.corp',
    role: 'it_site_admin',
    title: 'IT Site Administrator',
    department: 'Industrial IT',
    description: 'Outside Approver: AD / Entra ID OU Ingress Approvals, PKI & Plant Networks'
  },
  {
    id: 'usr-engadmin-1',
    name: 'Engineering Administrator',
    email: 'eng.admin@heimdall.dev',
    role: 'engineering_admin',
    title: 'Engineering Administrator',
    department: 'Functional Engineering Systems',
    description: 'Engineering Admin: Functional Settings, OT Telemetry & App Users'
  },
  {
    id: 'usr-manager-andras',
    name: 'András Molnár (Plant Manager)',
    email: 'andras.manager@heimdall.dev',
    role: 'manager',
    title: 'Plant Operations Manager',
    department: 'Plant Operations',
    description: 'Line Management: Plant Manager (All Teams & Technologies)'
  },
  {
    id: 'usr-op-planner-1',
    name: 'András Molnár (Operative Planner)',
    email: 'andras.planner@factory.corp',
    role: 'operative_planner',
    title: 'Operative Line Planner',
    department: 'Line Operations Planning',
    description: 'Outside Approver: Line Stops, Production Windows & Shift Quotas'
  },
  {
    id: 'usr-gl-assy-1',
    name: 'Sally Vance (Group Leader – Fastening & Assembly)',
    email: 'sally.vance@factory.corp',
    role: 'group_leader',
    title: 'Engineering Group Leader',
    department: 'Fastening & Assembly',
    description: 'Engineering Group Leader: Supervises Screwing & Dispensing Stations'
  },
  {
    id: 'usr-ferenc',
    name: 'Shift Leader Ferenc',
    email: 'ferenc.leader@heimdall.dev',
    role: 'shift_leader',
    title: 'Shift Operations Leader',
    department: 'Shift Operations',
    description: 'Tier 2: Technician Shift Leader (Shift Technicians & Absences)'
  },
  {
    id: 'usr-eng-robotics-1',
    name: 'Alex Novak (Robotics & SMT Controls Engineer)',
    email: 'alex.novak@factory.corp',
    role: 'engineer',
    title: 'Controls & Robotics Engineer',
    department: 'Automation & Controls',
    description: 'Discipline Specialist: KUKA / Fanuc Manipulators & AOI Inspection'
  },
  {
    id: 'usr-tech-welding-1',
    name: 'István Kovács (Laser Welding & Mechanical Tech)',
    email: 'istvan.kovacs@factory.corp',
    role: 'technician',
    title: 'Maintenance Technician',
    department: 'Laser Welding Maintenance',
    description: 'Shop-Floor Specialist: Laser Welding Maintenance & Calibration'
  }
] : []

const fallbackSimulatedPersona = ref<DemoPersona | null>(null)
const fallbackAdminRoleDelegation = ref<AdminRoleDelegation>({ ...DEFAULT_ADMIN_ROLE_DELEGATION })
const fallbackAdminRoleDelegationLoaded = ref(false)

export const useAuthSession = () => {
  const { enableDevFeatures, enableDebugFeatures } = useFeatureFlags()
  // Persona simulation is a dev / debug feature: dev builds only (`__HEIMDALL_DEV__`), and there with
  // HEIMDALL_ENABLE_DEV or HEIMDALL_ENABLE_DEBUG. A production build never simulates a persona.
  const isPersonaSimulationAllowed = computed(() => __HEIMDALL_DEV__ && (enableDevFeatures.value || enableDebugFeatures.value))

  // better-auth's Vue stores subscribe to the client's module-level atoms and unsubscribe when the
  // current effect scope is disposed. Component scopes are never disposed during SSR, so on the
  // server every render left its listeners (about 48 per page) on the shared atoms. There, the
  // subscriptions live in a scope that is stopped once the page has been rendered.
  const serverStoreScope = import.meta.server ? effectScope(true) : null
  const sessionQuery = serverStoreScope ? serverStoreScope.run(() => authClient.useSession())! : authClient.useSession()
  const activeOrgQuery = serverStoreScope ? serverStoreScope.run(() => authClient.useActiveOrganization())! : authClient.useActiveOrganization()
  if (serverStoreScope) {
    const nuxtApp = tryUseNuxtApp()
    if (nuxtApp) {
      nuxtApp.hooks.hookOnce('app:rendered', () => serverStoreScope.stop())
      nuxtApp.hooks.hookOnce('app:error', () => serverStoreScope.stop())
    } else {
      serverStoreScope.stop()
    }
  }
  const isSwitchingOrg = ref(false)

  const testCookie = typeof useCookie !== 'undefined'
    ? useCookie('heimdall_test_session')
    : ref<string | null>(null)

  const personaCookie = typeof useCookie !== 'undefined'
    ? useCookie<DemoPersona | null>('heimdall_simulated_persona', {
        default: () => null,
        sameSite: 'lax',
        path: '/'
      })
    : ref<DemoPersona | null>(null)

  const defaultTestUser = DEMO_PERSONAS[0]
  // The e2e bypass cookie (`heimdall_test_session=true`) stands for a signed-in sysadmin persona in
  // the client only where persona simulation is allowed (dev build with dev or debug features on);
  // elsewhere the cookie means nothing. It used to yield a sysadmin and a synthetic organisation in
  // every build.
  const isTestSession = computed(() => isPersonaSimulationAllowed.value && testCookie.value === 'true' && !!defaultTestUser)

  const getStoredPersona = (): DemoPersona | null => {
    if (!isPersonaSimulationAllowed.value) {
      return null
    }
    if (personaCookie.value) {
      return personaCookie.value
    }
    return null
  }

  // Simulated persona state for testing / role switching
  const simulatedPersona = typeof useState !== 'undefined'
    ? useState<DemoPersona | null>('auth_simulated_persona', () => getStoredPersona())
    : fallbackSimulatedPersona

  // Re-hydrate from legacy localStorage only in onMounted (after hydration completes)
  // so that we NEVER cause SSR hydration mismatches
  if (typeof window !== 'undefined' && getCurrentInstance()) {
    onMounted(() => {
      if (!simulatedPersona.value && isPersonaSimulationAllowed.value && window.localStorage) {
        try {
          const raw = localStorage.getItem('heimdall_simulated_persona')
          if (raw) {
            const parsed = JSON.parse(raw)
            if (parsed) {
              setSimulatedPersona(parsed)
            }
          }
        } catch {
          // Unreadable stored persona: start without one.
        }
      }
    })
  }

  const authUserState = typeof useState !== 'undefined'
    ? useState<AuthSessionState | null>('auth_user_session', () => null)
    : ref(null)

  const session = computed(() => {
    if (simulatedPersona.value) {
      return { user: simulatedPersona.value }
    }
    if (authUserState.value?.user) {
      return { user: authUserState.value.user }
    }
    return sessionQuery.value?.data || (isTestSession.value ? { user: defaultTestUser! } : null)
  })

  const user = computed(() => {
    if (simulatedPersona.value) return simulatedPersona.value
    if (authUserState.value?.user) return authUserState.value.user
    return session.value?.user || (isTestSession.value ? defaultTestUser! : null)
  })

  const isAuthenticated = computed(() => !!user.value)
  // No role means the backend's default role, never an administrator.
  const userRole = computed<string>(() => user.value?.role || DEFAULT_ROLE)
  // No active organisation is `null` ("no data"), except for the dev e2e bypass session.
  const activeOrg = computed(() => activeOrgQuery.value?.data
    || (__HEIMDALL_DEV__ && isTestSession.value ? { id: 'org-platform', name: 'Platform Operations (Synthetic AI Guild)' } : null))

  // Admin Role Delegation (System Settings, system_admin controlled). Off until the backend value
  // says otherwise - the same value the BFF and the backend enforce (app/utils/adminRoleDelegation.ts).
  const adminRoleDelegation = typeof useState !== 'undefined'
    ? useState<AdminRoleDelegation>('admin_role_delegation', () => ({ ...DEFAULT_ADMIN_ROLE_DELEGATION }))
    : fallbackAdminRoleDelegation
  const adminRoleDelegationLoaded = typeof useState !== 'undefined'
    ? useState<boolean>('admin_role_delegation_loaded', () => false)
    : fallbackAdminRoleDelegationLoaded

  // Exact role names, never substrings: a role such as `not_an_admin` must not read as an admin.
  const hasRole = (...roles: readonly string[]) => splitRoles(userRole.value).some(r => roles.includes(r))

  // Administrator flags use the role sets of the backend policies (shared/roles.ts mirrors
  // Program.cs), so the UI offers exactly what the backend will accept.
  // The plant director reads and writes plant data in every organisation (`canAccessEveryOrganization`,
  // `canManageOrganizations` and every plant-data policy) but holds no system administration:
  // `canAdministerSystem`, `canManageUsers`, `canManageActiveDirectory` and `canManagePlugins` are
  // false for it, so administration entries and controls are locked instead of answering 403.
  const isSystemAdmin = computed(() => hasRole('system_admin'))
  const isHeimdallAdmin = computed(() => isOrganizationAdminRole(userRole.value))
  const isItAdmin = computed(() => actsAsItAdmin(userRole.value, adminRoleDelegation.value))
  const isItSiteAdmin = computed(() => isItAdmin.value)
  const isEngineeringAdmin = computed(() => roleSatisfies(userRole.value, 'EngineeringAdministration'))
  const isPlantDirector = computed(() => hasRole('system_admin', 'plant_director'))
  // Non-admin tiers: exact role sets from app/utils/roles.ts (UI_ROLE_TIERS), not substring regexes.
  const isPlantEngineeringManager = computed(() => roleInTier(userRole.value, 'plantEngineeringManager'))
  const isSeniorEngineeringManager = computed(() => roleInTier(userRole.value, 'seniorEngineeringManager'))
  const isOperativePlanner = computed(() => roleInTier(userRole.value, 'operativePlanner'))
  const isAdmin = computed(() => roleInTier(userRole.value, 'administrator'))
  const isEngineeringManager = computed(() => roleInTier(userRole.value, 'engineeringManager'))
  const isGroupLeader = computed(() => roleInTier(userRole.value, 'groupLeader'))
  const isShiftLeader = computed(() => roleInTier(userRole.value, 'shiftLeader'))
  const isEngineer = computed(() => roleInTier(userRole.value, 'engineer'))
  const isTechnician = computed(() => roleInTier(userRole.value, 'technician'))

  // Plant line management dedication tier
  const dedicationTier = computed<DedicationTier>(() => dedicationTierOf(userRole.value))

  // User administration goes through Better-Auth's admin plugin, which accepts USER_ADMIN_ROLES only.
  // Engineering administrators additionally depend on the delegation switch (enforced by adminGuard).
  const canManageUsers = computed(() => mayAdministerUsers(userRole.value, adminRoleDelegation.value))
  const canCreateUserRoles = computed(() => canManageUsers.value)
  const canCreateRoles = computed(() => canCreateUserRoles.value)
  const canManageActiveDirectory = computed(() => isItAdmin.value)
  const canManageFunctionalSettings = computed(() => roleSatisfies(userRole.value, 'FunctionalSettingsManagement'))
  const canManageEndpoints = computed(() => roleSatisfies(userRole.value, 'EndpointConfigManagement'))
  const canExecuteRemote = computed(() => roleSatisfies(userRole.value, 'RemoteExecution'))
  const canAdministerSystem = computed(() => roleSatisfies(userRole.value, 'SystemAdministration'))
  /** Not tenant-scoped: plant data of every organisation (platform administrators and the plant director). */
  const canAccessEveryOrganization = computed(() => hasPlantWideAccess(userRole.value))
  /** The OrganizationManagement policy: by role, or by the explicit `organizations.manage` grant. */
  const canManageOrganizations = computed(() => roleCanManageOrganizations(userRole.value, (user.value as { permissions?: unknown } | null)?.permissions))
  /** Agent plugins (inspect, register / countersign, push, delete): endpoint configuration without the plant director. */
  const canManagePlugins = computed(() => roleSatisfies(userRole.value, 'PluginManagement'))
  const canApproveLineStops = computed(() => roleSatisfies(userRole.value, 'LineStopRequest'))

  const setSimulatedPersona = (persona: DemoPersona | null) => {
    if (persona && !isPersonaSimulationAllowed.value) {
      if (__HEIMDALL_DEV__) console.warn('[useAuthSession] Persona simulation blocked: dev and debug features are disabled.')
      return
    }
    simulatedPersona.value = persona
    if (personaCookie) {
      personaCookie.value = persona
    }
    if (typeof window !== 'undefined' && window.localStorage) {
      try {
        if (persona) {
          localStorage.setItem('heimdall_simulated_persona', JSON.stringify(persona))
        } else {
          localStorage.removeItem('heimdall_simulated_persona')
        }
      } catch {
        // Storage unavailable (private mode, quota): the persona lives for this page only.
      }
    }
  }

  const clearSimulatedPersona = () => {
    setSimulatedPersona(null)
  }

  const setAdminRoleDelegation = (delegation: Partial<AdminRoleDelegation>) => {
    adminRoleDelegation.value = normalizeAdminRoleDelegation({ ...adminRoleDelegation.value, ...delegation })
  }

  /** Loads the effective delegation once per app (BFF `/api/system/admin-role-delegation`); stays off on failure. */
  const loadAdminRoleDelegation = async (force = false) => {
    if ((adminRoleDelegationLoaded.value && !force) || typeof $fetch === 'undefined') return
    adminRoleDelegationLoaded.value = true
    try {
      adminRoleDelegation.value = normalizeAdminRoleDelegation(await $fetch('/api/system/admin-role-delegation'))
    } catch {
      adminRoleDelegation.value = { ...DEFAULT_ADMIN_ROLE_DELEGATION }
    }
  }

  // The delegation only changes the flags of Heimdall and engineering administrators.
  if (typeof window !== 'undefined' && getCurrentInstance()) {
    onMounted(() => {
      if (isAuthenticated.value && !simulatedPersona.value && hasRole('heimdall_admin', 'admin', 'engineering_admin')) {
        void loadAdminRoleDelegation()
      }
    })
  }

  const switchOrganization = async (organizationId: string) => {
    isSwitchingOrg.value = true
    try {
      await authClient.organization.setActive({ organizationId })
    } finally {
      isSwitchingOrg.value = false
    }
  }

  const signOut = async () => {
    testCookie.value = null
    if (personaCookie) {
      personaCookie.value = null
    }
    setSimulatedPersona(null)
    if (typeof window !== 'undefined' && window.localStorage) {
      try {
        localStorage.removeItem('heimdall_simulated_persona')
        localStorage.removeItem('auth_simulated_persona')
      } catch {
        // Storage unavailable: nothing stored to clear.
      }
    }
    if (typeof useState !== 'undefined') {
      const authSession = useState<AuthSessionState | null>('auth_user_session', () => null)
      authSession.value = null
    }
    try {
      await authClient.signOut()
    } catch (e) {
      console.warn('[useAuthSession] signOut error:', e)
    }
    if (typeof window !== 'undefined') {
      window.location.href = '/auth/login'
    } else if (typeof navigateTo !== 'undefined') {
      await navigateTo('/auth/login')
    }
  }

  return {
    session,
    user,
    isAuthenticated,
    userRole,
    activeOrg,
    isAdmin,
    isSystemAdmin,
    isPlantDirector,
    isPlantEngineeringManager,
    isSeniorEngineeringManager,
    isHeimdallAdmin,
    isItAdmin,
    isItSiteAdmin,
    isEngineeringAdmin,
    isOperativePlanner,
    isEngineeringManager,
    isGroupLeader,
    isShiftLeader,
    isEngineer,
    isTechnician,
    dedicationTier,
    simulatedPersona,
    setSimulatedPersona,
    clearSimulatedPersona,
    isPersonaSimulationAllowed,
    adminRoleDelegation,
    setAdminRoleDelegation,
    loadAdminRoleDelegation,
    canManageUsers,
    canCreateUserRoles,
    canCreateRoles,
    canManageActiveDirectory,
    canManageFunctionalSettings,
    canManageEndpoints,
    canExecuteRemote,
    canAdministerSystem,
    canAccessEveryOrganization,
    canManageOrganizations,
    canManagePlugins,
    canApproveLineStops,
    isSwitchingOrg,
    switchOrganization,
    signOut,
    DEMO_PERSONAS
  }
}
