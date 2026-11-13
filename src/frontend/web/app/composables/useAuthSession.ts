import { computed, ref, onMounted, getCurrentInstance, effectScope } from 'vue'
import { authClient } from '~/utils/auth-client'
import { useFeatureFlags } from '~/composables/useFeatureFlags'
import {
  DEFAULT_ROLE,
  isOrganizationAdminRole,
  roleSatisfies,
  splitRoles
} from '~/utils/roles'
import {
  actsAsItAdmin,
  DEFAULT_ADMIN_ROLE_DELEGATION,
  mayAdministerUsers,
  normalizeAdminRoleDelegation,
  type AdminRoleDelegation
} from '~/utils/adminRoleDelegation'

export interface DemoPersona {
  id: string
  name: string
  email: string
  role: 'system_admin' | 'heimdall_admin' | 'plant_director' | 'plant_engineering_manager' | 'senior_engineering_manager' | 'it_site_admin' | 'it_admin' | 'engineering_admin' | 'operative_planner' | 'manager' | 'group_leader' | 'shift_leader' | 'engineer' | 'technician' | 'admin'
  description?: string
  title?: string
  department?: string
}

export const DEMO_PERSONAS: DemoPersona[] = [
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
    description: 'Executive: Final Approval, Line Stop Authorization & Plant-Wide Read Access'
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
]

const fallbackSimulatedPersona = ref<DemoPersona | null>(null)
const fallbackAdminRoleDelegation = ref<AdminRoleDelegation>({ ...DEFAULT_ADMIN_ROLE_DELEGATION })
const fallbackAdminRoleDelegationLoaded = ref(false)

export const useAuthSession = () => {
  const { enableDevFeatures, enableDebugFeatures } = useFeatureFlags()
  const isPersonaSimulationAllowed = computed(() => enableDevFeatures.value || enableDebugFeatures.value)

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

  const getStoredPersona = (): DemoPersona | null => {
    if (!enableDevFeatures.value && !enableDebugFeatures.value) {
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
        } catch {}
      }
    })
  }

  const authUserState = typeof useState !== 'undefined'
    ? useState<{ authenticated: boolean; user?: any } | null>('auth_user_session', () => null)
    : ref(null)

  const session = computed(() => {
    if (simulatedPersona.value) {
      return { user: simulatedPersona.value }
    }
    if (authUserState.value?.user) {
      return { user: authUserState.value.user }
    }
    return sessionQuery.data?.value || (testCookie.value === 'true' ? { user: defaultTestUser } : null)
  })

  const user = computed(() => {
    if (simulatedPersona.value) return simulatedPersona.value
    if (authUserState.value?.user) return authUserState.value.user
    return session.value?.user || (testCookie.value === 'true' ? defaultTestUser : null)
  })

  const isAuthenticated = computed(() => !!user.value)
  // No role means the backend's default role, never an administrator.
  const userRole = computed<string>(() => (user.value as any)?.role || DEFAULT_ROLE)
  const activeOrg = computed(() => activeOrgQuery.data?.value || { id: 'org-platform', name: 'Platform Operations (Synthetic AI Guild)' })

  // Admin Role Delegation (System Settings, system_admin controlled). Off until the backend value
  // says otherwise - the same value the BFF and the backend enforce (app/utils/adminRoleDelegation.ts).
  const adminRoleDelegation = typeof useState !== 'undefined'
    ? useState<AdminRoleDelegation>('admin_role_delegation', () => ({ ...DEFAULT_ADMIN_ROLE_DELEGATION }))
    : fallbackAdminRoleDelegation
  const adminRoleDelegationLoaded = typeof useState !== 'undefined'
    ? useState<boolean>('admin_role_delegation_loaded', () => false)
    : fallbackAdminRoleDelegationLoaded

  // Lean & mean regex pattern matching helper
  const match = (...patterns: (RegExp | string)[]) => {
    const r = (userRole.value || '').toLowerCase()
    return patterns.some(p => typeof p === 'string' ? r === p.toLowerCase() : p.test(r))
  }

  // Exact role names, never substrings: a role such as `not_an_admin` must not read as an admin.
  const hasRole = (...roles: readonly string[]) => splitRoles(userRole.value).some(r => roles.includes(r))

  // Administrator flags use the role sets of the backend policies (app/utils/roles.ts mirrors
  // Program.cs), so the UI offers exactly what the backend will accept.
  const isSystemAdmin = computed(() => hasRole('system_admin'))
  const isHeimdallAdmin = computed(() => isOrganizationAdminRole(userRole.value))
  const isItAdmin = computed(() => actsAsItAdmin(userRole.value, adminRoleDelegation.value))
  const isItSiteAdmin = computed(() => isItAdmin.value)
  const isEngineeringAdmin = computed(() => roleSatisfies(userRole.value, 'EngineeringAdministration'))
  const isPlantDirector = computed(() => hasRole('system_admin', 'plant_director'))
  const isPlantEngineeringManager = computed(() => isPlantDirector.value || match(/plant_engineering_manager/))
  const isSeniorEngineeringManager = computed(() => isPlantEngineeringManager.value || match(/senior_engineering_manager/))
  const isOperativePlanner = computed(() => isSystemAdmin.value || match(/operative_planner/, /manager/, /plant_director/))

  // Broad role groups (pattern-driven)
  // Every administrator role plus the plant director (was a `/admin/` substring match).
  const isAdmin = computed(() => hasRole('system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin'))
  const isEngineeringManager = computed(() => isAdmin.value || match(/manager/, /operative_planner/))
  const isGroupLeader = computed(() => isEngineeringManager.value || match(/group_leader/, /lead_engineer/, /team_lead/))
  const isShiftLeader = computed(() => isEngineeringManager.value || match(/shift_leader/, /group_leader/))
  const isEngineer = computed(() => isAdmin.value || isEngineeringManager.value || match(/engineer/, /team_lead/))
  const isTechnician = computed(() => isEngineer.value || match(/technician/, /shift_leader/))

  // Plant Line Management Dedication Tier
  const dedicationTier = computed<'self' | 'shift' | 'group' | 'manager'>(() => {
    if (match(/manager|operative_planner|admin/)) return 'manager'
    if (match(/group_leader|lead_engineer|team_lead/)) return 'group'
    if (match(/shift_leader/)) return 'shift'
    return 'self'
  })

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
  const canApproveLineStops = computed(() => roleSatisfies(userRole.value, 'LineStopRequest'))

  const setSimulatedPersona = (persona: DemoPersona | null) => {
    if (persona && !enableDevFeatures.value && !enableDebugFeatures.value) {
      console.warn('[useAuthSession] Persona simulation blocked: dev and debug features are disabled.')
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
      } catch {}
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
      } catch {}
    }
    if (typeof useState !== 'undefined') {
      const authSession = useState<{ authenticated: boolean; user?: any } | null>('auth_user_session', () => null)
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
    canApproveLineStops,
    isSwitchingOrg,
    switchOrganization,
    signOut,
    DEMO_PERSONAS
  }
}
