import { randomUUID } from 'node:crypto'
import { getPlantTechnicianRules } from './datasetLoader'
import { featureFlags } from './featureFlags'
import { ensureBetterAuthProfile } from './authProfiles'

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

export const SEEDED_CANDIDATES: CandidateUser[] = [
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
]

export interface TechnicianRuleEntry {
  id: string
  name?: string
  technicianId?: string
  technicianName: string
  technicianEmail?: string
  scopeType: 'technology' | 'group' | 'machine'
  targetId: string // e.g. 'Milling', 'grp-line06', 'STATION-OP10-01'
  categoryFilter?: string // e.g. 'Mechanical', 'Controls'
  backupTechnicianId?: string
  backupTechnicianName?: string
  assignedByRole?: string
  assignedByUserId?: string
  assignedByUserName?: string
}

export interface ShiftAbsenceEntry {
  id: string
  technicianId: string
  technicianName: string
  reason: 'Sick' | 'Emergency' | 'Vacation' | 'Training' | 'Unplanned'
  startDate: string
  endDate: string
  markedBy: string
  backupTechnicianId?: string
  backupTechnicianName?: string
  active: boolean
}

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

const FALLBACK_RULES: TechnicianRuleEntry[] = [
  {
    id: 'rule-sally-milling',
    name: 'Milling Technology Specialist',
    technicianId: 'usr-sally',
    technicianName: 'Engineer Sally',
    technicianEmail: 'sally.milling@heimdall.dev',
    scopeType: 'technology',
    targetId: 'Milling',
    backupTechnicianId: 'usr-varga',
    backupTechnicianName: 'Gábor Varga',
    assignedByRole: 'group_leader',
    assignedByUserName: 'Engineer Orwell'
  },
  {
    id: 'rule-orwell-audi',
    name: 'AUDI Line 06 Mechanical Lead',
    technicianId: 'usr-orwell',
    technicianName: 'Engineer Orwell',
    technicianEmail: 'orwell.audi@heimdall.dev',
    scopeType: 'group',
    targetId: 'grp-line06',
    categoryFilter: 'Mechanical',
    backupTechnicianId: 'usr-nemeth',
    backupTechnicianName: 'Zoltán Németh',
    assignedByRole: 'group_leader',
    assignedByUserName: 'Engineer Orwell'
  },
  {
    id: 'rule-katalin-aoi',
    name: 'Vision & AOI Technology Lead',
    technicianId: 'usr-katalin',
    technicianName: 'Katalin Nagy',
    technicianEmail: 'katalin.aoi@heimdall.dev',
    scopeType: 'technology',
    targetId: 'Automatic Optical Inspection',
    backupTechnicianId: 'usr-varga',
    backupTechnicianName: 'Gábor Varga',
    assignedByRole: 'manager',
    assignedByUserName: 'András Molnár (Plant Manager)'
  }
]

function loadInitialRules(): TechnicianRuleEntry[] {
  const result: TechnicianRuleEntry[] = featureFlags.enableDevFeatures ? [...FALLBACK_RULES] : []
  try {
    const datasetRules = getPlantTechnicianRules()
    if (datasetRules && datasetRules.length > 0) {
      for (const r of datasetRules) {
        if (!result.some(existing => existing.id === r.id)) {
          const raw = (r.scopeType || '').toLowerCase().trim()
          const normScope: ScopeType = raw.includes('tech') ? 'technology' : (raw.includes('group') || raw.includes('line')) ? 'group' : 'machine'
          result.push({
            id: r.id,
            name: r.name,
            technicianId: r.technicianId,
            technicianName: r.technicianName,
            technicianEmail: r.technicianEmail,
            scopeType: normScope,
            targetId: r.targetId,
            categoryFilter: r.categoryFilter,
            backupTechnicianId: r.backupTechnicianId,
            backupTechnicianName: r.backupTechnicianName,
            assignedByRole: r.assignedByRole
          })
        }
      }
    }
  } catch {
    // Dataset not available, use fallback
  }
  return result
}

const rules: TechnicianRuleEntry[] = loadInitialRules()

const INITIAL_ABSENCES: ShiftAbsenceEntry[] = [
  {
    id: 'abs-001',
    technicianId: 'usr-kovacs',
    technicianName: 'István Kovács',
    reason: 'Vacation',
    startDate: new Date(Date.now() - 24 * 3600 * 1000).toISOString(),
    endDate: new Date(Date.now() + 48 * 3600 * 1000).toISOString(),
    markedBy: 'Shift Leader Ferenc',
    backupTechnicianId: 'usr-varga',
    backupTechnicianName: 'Gábor Varga',
    active: true
  }
]

const absences: ShiftAbsenceEntry[] = featureFlags.enableDevFeatures ? [...INITIAL_ABSENCES] : []

const INITIAL_TEAMS_OOO: TeamsOooEntry[] = [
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
]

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

export function getAllRules(): TechnicianRuleEntry[] {
  return rules
}

export function createRule(data: {
  name?: string
  technicianId?: string
  technicianName: string
  technicianEmail?: string
  scopeType: string
  targetId?: string
  target?: string
  categoryFilter?: string
  backupTechnicianId?: string
  backupTechnicianName?: string
  backupTechnician?: string
  role?: string
}, caller: DedicationCaller): TechnicianRuleEntry {
  const normScope = normalizeScopeType(data.scopeType)
  const targetId = data.targetId || data.target || ''

  // Governance runs against the signed-in caller only; client-sent callerRole / assignedBy* fields
  // are not part of the data and are never read.
  const callerRole = caller.role
  const callerUserName = caller.userName
  const callerUserId = caller.userId

  // Run governance verification
  const check = validateDedicationGovernance({
    callerRole,
    callerUserName,
    callerUserId,
    technicianName: data.technicianName,
    technicianId: data.technicianId,
    scopeType: normScope
  })

  if (!check.authorized) {
    const err: any = new Error(check.error || 'Unauthorized dedication')
    err.statusCode = 403
    throw err
  }

  const matchedTech = findCandidateByNameOrId(data.technicianName)
  const matchedBackup = data.backupTechnician || data.backupTechnicianName
    ? findCandidateByNameOrId(data.backupTechnician || data.backupTechnicianName || '')
    : undefined

  const newRule: TechnicianRuleEntry = {
    id: `rule-${randomUUID().slice(0, 8)}`,
    name: data.name || `${data.technicianName} [${normScope.toUpperCase()}: ${targetId}]`,
    technicianId: data.technicianId || matchedTech?.id || `tech-${randomUUID().slice(0, 6)}`,
    technicianName: data.technicianName,
    technicianEmail: data.technicianEmail || matchedTech?.email,
    scopeType: normScope,
    targetId,
    categoryFilter: data.categoryFilter || undefined,
    backupTechnicianId: data.backupTechnicianId || matchedBackup?.id,
    backupTechnicianName: data.backupTechnicianName || data.backupTechnician,
    assignedByRole: callerRole,
    assignedByUserId: callerUserId,
    assignedByUserName: callerUserName
  }

  rules.push(newRule)

  // Guarantee technician and backup have Better-Auth profiles
  if (newRule.technicianId) {
    ensureBetterAuthProfile(newRule.technicianId, {
      name: newRule.technicianName,
      email: newRule.technicianEmail,
      role: 'technician'
    }).catch(() => {})
  }
  if (newRule.backupTechnicianId) {
    ensureBetterAuthProfile(newRule.backupTechnicianId, {
      name: newRule.backupTechnicianName,
      role: 'technician'
    }).catch(() => {})
  }

  return newRule
}

export function deleteRule(id: string): boolean {
  const idx = rules.findIndex(r => r.id === id)
  if (idx === -1) return false
  rules.splice(idx, 1)
  return true
}

export function getAllAbsences(): ShiftAbsenceEntry[] {
  return absences
}

export function getActiveAbsences(): ShiftAbsenceEntry[] {
  return absences.filter(a => a.active)
}

export function createAbsence(data: Omit<ShiftAbsenceEntry, 'id' | 'active'>): ShiftAbsenceEntry {
  const newAbsence: ShiftAbsenceEntry = {
    id: `abs-${randomUUID().slice(0, 8)}`,
    ...data,
    active: true
  }

  // Guarantee technician and backup have Better-Auth profiles
  if (newAbsence.technicianId) {
    ensureBetterAuthProfile(newAbsence.technicianId, {
      name: newAbsence.technicianName,
      role: 'technician'
    }).catch(() => {})
  }
  if (newAbsence.backupTechnicianId) {
    ensureBetterAuthProfile(newAbsence.backupTechnicianId, {
      name: newAbsence.backupTechnicianName,
      role: 'technician'
    }).catch(() => {})
  }

  absences.unshift(newAbsence)
  return newAbsence
}

export function resolveAbsence(id: string): boolean {
  const abs = absences.find(a => a.id === id)
  if (!abs) return false
  abs.active = false
  return true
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

export function isPersonAvailable(technicianIdOrName: string): { available: boolean; reason?: string; backupName?: string } {
  const query = technicianIdOrName.toLowerCase().trim()

  // Check shift absence
  const absence = absences.find(a =>
    a.active && (
      a.technicianId.toLowerCase() === query ||
      a.technicianName.toLowerCase() === query ||
      a.technicianName.toLowerCase().includes(query)
    )
  )
  if (absence) {
    return {
      available: false,
      reason: `Shift absence: ${absence.reason} (Marked by ${absence.markedBy})`,
      backupName: absence.backupTechnicianName
    }
  }

  // Check Teams OOO
  const ooo = teamsOoo.find(t =>
    t.isOutOfOffice && (
      t.userId.toLowerCase() === query ||
      t.displayName.toLowerCase() === query ||
      t.displayName.toLowerCase().includes(query)
    )
  )
  if (ooo) {
    return {
      available: false,
      reason: `Teams Out of Office: ${ooo.oooMessage || 'Away'}`,
      backupName: 'On-duty shift supervisor'
    }
  }

  return { available: true }
}
