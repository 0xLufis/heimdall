import { featureFlags } from './featureFlags'

/*
 * What the BFF still needs of the former technician rules store: the dedication governance check of
 * `POST /api/technicians/rules` (rules themselves live in the backend, `/api/v1/technician/rules`)
 * and the simulated Teams out-of-office statuses of `/api/integrations/teams/ooo`. The BFF-local
 * rules, shift absences and availability check (fixture rules loaded in every build) were used by
 * tests only and were removed.
 */

export type ScopeType = 'technology' | 'group' | 'machine'
export type UserRoleType = 'technician' | 'engineer' | 'shift_leader' | 'group_leader' | 'manager' | 'admin'

export interface CandidateUser {
  id: string
  name: string
  email: string
  role: UserRoleType
  department: string
  specialization?: string
  isOutOfOffice?: boolean
  assignedRulesCount: number
}

/**
 * Sample people the dedication governance knows the role of (a shift leader may not dedicate an
 * engineer, a group leader no manager). Compiled only into dev builds (`__HEIMDALL_DEV__`; a
 * production `nuxi build` drops the literal): a release build knows no target roles, so these
 * target-role checks do not apply there (the caller-role checks do).
 */
export const SEEDED_CANDIDATES: CandidateUser[] = __HEIMDALL_DEV__ ? [
  {
    id: 'usr-sally',
    name: 'Engineer Sally',
    email: 'sally.milling@heimdall.dev',
    role: 'engineer',
    department: 'Milling & Machining',
    specialization: 'Milling Technology & CNC Tooling',
    isOutOfOffice: false,
    assignedRulesCount: 1
  },
  {
    id: 'usr-orwell',
    name: 'Engineer Orwell',
    email: 'orwell.audi@heimdall.dev',
    role: 'group_leader',
    department: 'Battery Assembly (AUDI)',
    specialization: 'Mechanical Engineering & Robotics',
    isOutOfOffice: true,
    assignedRulesCount: 1
  },
  {
    id: 'usr-katalin',
    name: 'Katalin Nagy',
    email: 'katalin.aoi@heimdall.dev',
    role: 'group_leader',
    department: 'Quality & Vision AI',
    specialization: 'Automatic Optical Inspection & Cognex',
    isOutOfOffice: false,
    assignedRulesCount: 1
  },
  {
    id: 'usr-ferenc',
    name: 'Shift Leader Ferenc',
    email: 'ferenc.leader@heimdall.dev',
    role: 'shift_leader',
    department: 'Production Shift A',
    specialization: 'Shift Operations & Absence Management',
    isOutOfOffice: false,
    assignedRulesCount: 0
  },
  {
    id: 'usr-kovacs',
    name: 'István Kovács',
    email: 'istvan.kovacs@heimdall.dev',
    role: 'technician',
    department: 'Line 06 Mechanical',
    specialization: 'Bearing Replacement & Spindles',
    isOutOfOffice: false,
    assignedRulesCount: 0
  },
  {
    id: 'usr-varga',
    name: 'Gábor Varga',
    email: 'gabor.varga@heimdall.dev',
    role: 'technician',
    department: 'General Maintenance',
    specialization: 'Hydraulics & Dispensing Systems',
    isOutOfOffice: false,
    assignedRulesCount: 1
  },
  {
    id: 'usr-nemeth',
    name: 'Zoltán Németh',
    email: 'zoltan.nemeth@heimdall.dev',
    role: 'technician',
    department: 'Robotics & Fastening',
    specialization: 'KUKA Servo Drives & Fasteners',
    isOutOfOffice: false,
    assignedRulesCount: 0
  },
  {
    id: 'usr-horvath',
    name: 'Bence Horváth',
    email: 'bence.horvath@heimdall.dev',
    role: 'technician',
    department: 'Pressing & Fitting',
    specialization: 'Hydraulic Seals & Force Sensors',
    isOutOfOffice: false,
    assignedRulesCount: 0
  },
  {
    id: 'usr-pap',
    name: 'Orsolya Pap',
    email: 'orsolya.pap@heimdall.dev',
    role: 'engineer',
    department: 'Testing & Diagnostics',
    specialization: 'EOL Testing & Firmware Diagnostics',
    isOutOfOffice: false,
    assignedRulesCount: 0
  },
  {
    id: 'usr-manager-andras',
    name: 'András Molnár (Plant Manager)',
    email: 'andras.manager@heimdall.dev',
    role: 'manager',
    department: 'Plant Operations & Governance',
    specialization: 'Plant-wide Cluster Allocation',
    isOutOfOffice: false,
    assignedRulesCount: 0
  }
] : []

export interface TeamsOooEntry {
  id: string
  userId: string
  displayName: string
  email: string
  availability: 'Available' | 'Busy' | 'OutOfOffice' | 'Away'
  isOutOfOffice: boolean
  oooMessage?: string
  returnDate?: string
  simulated?: boolean
}

/** Simulated Teams presence of the sample people (dev builds only, like {@link SEEDED_CANDIDATES}). */
const INITIAL_TEAMS_OOO: TeamsOooEntry[] = __HEIMDALL_DEV__ ? [
  {
    id: 'usr-sally',
    userId: 'usr-sally',
    displayName: 'Engineer Sally',
    email: 'sally.milling@heimdall.dev',
    availability: 'Available',
    isOutOfOffice: false
  },
  {
    id: 'usr-orwell',
    userId: 'usr-orwell',
    displayName: 'Engineer Orwell',
    email: 'orwell.audi@heimdall.dev',
    availability: 'OutOfOffice',
    isOutOfOffice: true,
    oooMessage: 'Annual Leave — returning Monday 08:00',
    returnDate: '2026-09-08T08:00:00Z',
    simulated: true
  },
  {
    id: 'usr-varga',
    userId: 'usr-varga',
    displayName: 'Gábor Varga',
    email: 'gabor.varga@heimdall.dev',
    availability: 'Available',
    isOutOfOffice: false
  },
  {
    id: 'usr-nemeth',
    userId: 'usr-nemeth',
    displayName: 'Zoltán Németh',
    email: 'zoltan.nemeth@heimdall.dev',
    availability: 'Available',
    isOutOfOffice: false
  },
  {
    id: 'usr-katalin',
    userId: 'usr-katalin',
    displayName: 'Katalin Nagy',
    email: 'katalin.aoi@heimdall.dev',
    availability: 'Available',
    isOutOfOffice: false
  }
] : []

const teamsOoo: TeamsOooEntry[] = featureFlags.enableDevFeatures ? [...INITIAL_TEAMS_OOO] : []

export function normalizeScopeType(raw: string): ScopeType {
  const lower = (raw || '').toLowerCase().trim()
  if (lower.includes('tech')) return 'technology'
  if (lower.includes('group') || lower.includes('line')) return 'group'
  return 'machine'
}

export function findCandidateByNameOrId(nameOrId: string): CandidateUser | undefined {
  if (!nameOrId) return undefined
  const query = nameOrId.toLowerCase().trim()
  return SEEDED_CANDIDATES.find(c =>
    c.id.toLowerCase() === query ||
    c.name.toLowerCase() === query ||
    c.name.toLowerCase().includes(query)
  )
}

/** The signed-in caller of a dedication change, taken from the session (never from the request body). */
export interface DedicationCaller {
  role: string
  userId?: string
  userName?: string
}

/** The session user as a {@link DedicationCaller}. */
export function dedicationCallerFromUser(user: { id: string; name?: string; role: string }): DedicationCaller {
  return { role: user.role, userId: user.id, userName: user.name }
}

/**
 * Fields a client may not choose when creating a technician rule: who assigned it and with which
 * role. Removed from the body before it goes anywhere; the session values are set instead.
 */
export const CLIENT_CALLER_FIELDS = ['callerRole', 'callerUserName', 'callerUserId', 'assignedByRole', 'assignedByUserId', 'assignedByUserName'] as const

/**
 * Validates dedication authorization according to plant governance rules:
 * - Engineers & Technicians: Can only dedicate themselves.
 * - Shift Leaders: Can dedicate their shift technicians to machines / stations & lines.
 * - Group Leaders: Can dedicate their engineers & technicians to stations, lines AND technologies.
 * - Managers & Admins: Full authority to dedicate any team to any technology, line, or machine group.
 */
export function validateDedicationGovernance(params: {
  callerRole?: string
  callerUserName?: string
  callerUserId?: string
  technicianName: string
  technicianId?: string
  scopeType: ScopeType
}): { authorized: boolean; error?: string } {
  const role = (params.callerRole || '').toLowerCase().replace(/[\s_-]+/g, '_')
  const techName = params.technicianName.trim().toLowerCase()
  const techId = (params.technicianId || '').trim().toLowerCase()
  const callerName = (params.callerUserName || '').trim().toLowerCase()
  const callerId = (params.callerUserId || '').trim().toLowerCase()

  // 1. Tier 1: Engineers & Technicians
  if (role === 'engineer' || role === 'technician') {
    const isSelfName = callerName && (techName === callerName || techName.includes(callerName) || callerName.includes(techName))
    const isSelfId = callerId && (techId === callerId)
    if (!isSelfName && !isSelfId) {
      return {
        authorized: false,
        error: 'Governance violation: Engineers and technicians can only dedicate themselves.'
      }
    }
    return { authorized: true }
  }

  // 2. Tier 2: Shift Leaders
  if (role === 'shift_leader' || role === 'shiftleader') {
    // Cannot assign technology-wide engineering scope
    if (params.scopeType === 'technology') {
      return {
        authorized: false,
        error: 'Governance violation: Shift leaders can only dedicate technicians to stations and lines, not technology-wide engineering domains.'
      }
    }

    // Check if target is a known candidate
    const targetUser = findCandidateByNameOrId(params.technicianName) || (params.technicianId ? findCandidateByNameOrId(params.technicianId) : undefined)
    if (targetUser && targetUser.role !== 'technician') {
      return {
        authorized: false,
        error: `Governance violation: Shift leaders can only dedicate shift technicians, not ${targetUser.role.replace('_', ' ')}s.`
      }
    }

    return { authorized: true }
  }

  // 3. Tier 3: Group Leaders
  if (role === 'group_leader' || role === 'groupleader' || role === 'lead_engineer' || role === 'team_lead') {
    // Can dedicate technicians & engineers to stations, lines, AND technologies
    const targetUser = findCandidateByNameOrId(params.technicianName) || (params.technicianId ? findCandidateByNameOrId(params.technicianId) : undefined)
    if (targetUser && (targetUser.role === 'manager' || targetUser.role === 'admin')) {
      return {
        authorized: false,
        error: 'Governance violation: Group leaders cannot assign plant management or administrators.'
      }
    }
    return { authorized: true }
  }

  // 4. Tier 4: Managers & Admins
  if (!role) {
    return { authorized: false, error: 'Governance violation: the caller has no role.' }
  }
  if (role === 'manager' || role === 'admin' || role === 'system_admin') {
    // Full cross-cutting authority
    return { authorized: true }
  }

  return { authorized: true }
}

export function getTeamsOooStatuses(): TeamsOooEntry[] {
  return teamsOoo
}

/**
 * Sets a person's simulated Teams out-of-office flag. Exact id or display-name match only: the
 * route lets a caller toggle their own entry by id, and a substring match on display names let a
 * short id toggle somebody else's.
 */
export function toggleSimulatedOoo(userIdOrName: string, isOoo: boolean): TeamsOooEntry | undefined {
  const query = userIdOrName.toLowerCase().trim()
  if (!query) return undefined
  const entry = teamsOoo.find(e =>
    e.userId.toLowerCase() === query ||
    e.id.toLowerCase() === query ||
    e.displayName.toLowerCase() === query
  )
  if (entry) {
    entry.isOutOfOffice = isOoo
    entry.availability = isOoo ? 'OutOfOffice' : 'Available'
    entry.simulated = true
    if (isOoo && !entry.oooMessage) {
      entry.oooMessage = 'Simulated Out of Office (Teams sync)'
    }
  }
  return entry
}
