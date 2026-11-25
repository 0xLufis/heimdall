/**
 * Grouping views: personnel groups (teams), their members and dedications, and the dedications board
 * (machine groups x teams / technicians). Mirrors Heimdall.Contracts.Personnel (GroupingViewDtos.cs); enums
 * arrive as integers (see DelegationDisciplineValue).
 */

export interface PersonnelGroupMember {
  userId: string
  userName?: string | null
  email?: string | null
  role?: string | null
  joinedAt?: string
}

export interface PersonnelGroup {
  id: string
  name: string
  description?: string | null
  /** Integer DelegationDiscipline value. */
  discipline: number
  shiftPattern?: string | null
  organizationId?: string | null
  memberUserIds: string[]
  memberCount?: number
  members: PersonnelGroupMember[]
}

export interface PersonnelGroupRecipeDedication {
  recipeId: string
  recipeName: string
  discipline: number
  isActive: boolean
  role: 'primary' | 'maintenance' | 'escalation'
  technology?: string | null
  machineGroups: Array<{ id: string; name: string; groupType: string }>
}

export interface PersonnelGroupMachineDedication {
  ruleId: string
  machineId: string
  machineName: string
  customIdentifier?: string | null
  technology: string
}

export interface PersonnelGroupDetail extends PersonnelGroup {
  createdAt?: string
  recipeDedications: PersonnelGroupRecipeDedication[]
  machineDedications: PersonnelGroupMachineDedication[]
}

export interface DedicationMatrixMachineGroup {
  id: string
  name: string
  parentId?: string | null
  groupType: string
  organizationId?: string | null
  leadEngineerId?: string | null
  leadEngineerName?: string | null
  directMachineCount: number
}

export interface DedicationMatrixPersonnelGroup {
  id: string
  name: string
  discipline: number
  shiftPattern?: string | null
  organizationId?: string | null
  memberUserIds: string[]
}

export interface DedicationMatrixTechnician {
  userId: string
  userName: string
  personnelGroupIds: string[]
}

export type DedicationTargetType = 'group' | 'person'

export interface DedicationCell {
  machineGroupId: string
  targetType: DedicationTargetType
  targetId: string
  targetName: string
  isDirect: boolean
  sourceMachineGroupId: string
  sourceMachineGroupName: string
  /** 'recipe' (delegation recipe) or 'group_lead' (machine group lead engineer). */
  source: 'recipe' | 'group_lead' | string
  recipeId?: string | null
  recipeName?: string | null
  recipeIsActive?: boolean
}

export interface DedicationMatrix {
  machineGroups: DedicationMatrixMachineGroup[]
  personnelGroups: DedicationMatrixPersonnelGroup[]
  technicians: DedicationMatrixTechnician[]
  cells: DedicationCell[]
}

/** A board cell in the technicians view: the technician's own dedication, or one through a team. */
export interface TechnicianCoverage {
  cell: DedicationCell
  /** Set when the coverage comes from a team the technician belongs to. */
  viaGroup?: { id: string; name: string }
}
