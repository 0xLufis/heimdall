import type {
  DedicationCell, DedicationMatrix, DedicationMatrixMachineGroup, DedicationTargetType, TechnicianCoverage
} from '~/types/groups'
import { DelegationDisciplineValue } from '~/types/maintenance'

/** Display name of an integer DelegationDiscipline value. */
export function disciplineName(value: number | string | null | undefined): string {
  if (typeof value === 'string' && Number.isNaN(Number(value))) return value
  const n = Number(value)
  const entry = Object.entries(DelegationDisciplineValue).find(([, v]) => v === n)
  return entry ? entry[0] : 'General'
}

export const DISCIPLINE_OPTIONS = Object.entries(DelegationDisciplineValue).map(([label, value]) => ({ label, value }))

export const SHIFT_PATTERN_SUGGESTIONS = ['Shift 1', 'Shift 2', 'Shift 3', 'OfficeHours', '24/7 Continental', 'On-Call']

/** Up to two initials for an avatar. */
export function initials(name: string | null | undefined): string {
  // Words that do not start with a letter or digit ("(Demo)", "[Contractor]") give no initial (r9 B6: "A(").
  const parts = (name || '?').trim().split(/[\s._@-]+/).filter(w => /^[\p{L}\p{N}]/u.test(w))
  if (parts.length === 0) return '?'
  return ((parts[0]?.[0] ?? '?') + (parts.length > 1 ? parts[parts.length - 1]![0] : '')).toUpperCase()
}

/** Matrix rows in tree order (parents before children, siblings by name) with their depth. */
export function matrixRows(groups: readonly DedicationMatrixMachineGroup[]): Array<{ group: DedicationMatrixMachineGroup; depth: number; hasChildren: boolean }> {
  const ids = new Set(groups.map(g => g.id))
  const children = new Map<string, DedicationMatrixMachineGroup[]>()
  for (const g of groups) {
    const parent = g.parentId && ids.has(g.parentId) ? g.parentId : ''
    const list = children.get(parent) ?? []
    list.push(g)
    children.set(parent, list)
  }
  for (const list of children.values()) list.sort((a, b) => a.name.localeCompare(b.name))
  const rows: Array<{ group: DedicationMatrixMachineGroup; depth: number; hasChildren: boolean }> = []
  const seen = new Set<string>()
  const walk = (parent: string, depth: number) => {
    for (const g of children.get(parent) ?? []) {
      if (seen.has(g.id)) continue
      seen.add(g.id)
      rows.push({ group: g, depth, hasChildren: (children.get(g.id)?.length ?? 0) > 0 })
      walk(g.id, depth + 1)
    }
  }
  walk('', 0)
  // Groups only reachable through a cycle still get a row.
  for (const g of groups) if (!seen.has(g.id)) rows.push({ group: g, depth: 0, hasChildren: false })
  return rows
}

/** Cells keyed `${machineGroupId}|${targetType}|${targetId}`. */
export function indexCells(cells: readonly DedicationCell[]): Map<string, DedicationCell> {
  const map = new Map<string, DedicationCell>()
  for (const c of cells) map.set(cellKey(c.machineGroupId, c.targetType, c.targetId), c)
  return map
}

export const cellKey = (machineGroupId: string, targetType: DedicationTargetType, targetId: string) => `${machineGroupId}|${targetType}|${targetId}`

/**
 * What covers a technician on a machine group: their own dedication first, otherwise the teams they
 * belong to that are dedicated there (direct before inherited).
 */
export function technicianCoverage(matrix: DedicationMatrix, machineGroupId: string, userId: string, index = indexCells(matrix.cells)): TechnicianCoverage[] {
  const own = index.get(cellKey(machineGroupId, 'person', userId))
  const result: TechnicianCoverage[] = own ? [{ cell: own }] : []
  const technician = matrix.technicians.find(t => t.userId === userId)
  const teams = matrix.personnelGroups.filter(g => g.memberUserIds.includes(userId) || technician?.personnelGroupIds.includes(g.id))
  const viaTeams: TechnicianCoverage[] = []
  for (const team of teams) {
    const cell = index.get(cellKey(machineGroupId, 'group', team.id))
    if (cell) viaTeams.push({ cell, viaGroup: { id: team.id, name: team.name } })
  }
  viaTeams.sort((a, b) => Number(b.cell.isDirect) - Number(a.cell.isDirect))
  return [...result, ...viaTeams]
}

/** Machine groups a team is dedicated to directly (for the personnel-group cards). */
export function directMachineGroupsOf(matrix: DedicationMatrix | null | undefined, personnelGroupId: string): Array<{ id: string; name: string; recipeName?: string | null }> {
  if (!matrix) return []
  const names = new Map(matrix.machineGroups.map(g => [g.id, g.name]))
  return matrix.cells
    .filter(c => c.isDirect && c.targetType === 'group' && c.targetId === personnelGroupId)
    .map(c => ({ id: c.machineGroupId, name: names.get(c.machineGroupId) ?? c.machineGroupId, recipeName: c.recipeName }))
    .sort((a, b) => a.name.localeCompare(b.name))
}

/** Count of machine groups (direct + inherited) a team covers. */
export function coveredMachineGroupCount(matrix: DedicationMatrix | null | undefined, personnelGroupId: string): number {
  if (!matrix) return 0
  return new Set(matrix.cells.filter(c => c.targetType === 'group' && c.targetId === personnelGroupId).map(c => c.machineGroupId)).size
}

/** Short label of a cell's source, e.g. "Direct · recipe X" or "Inherited from Line 06". */
export function cellSourceLabel(cell: DedicationCell): string {
  const what = cell.source === 'group_lead' ? 'Group lead' : (cell.recipeName ? `Recipe ${cell.recipeName}` : 'Recipe')
  return cell.isDirect ? `Direct · ${what}` : `Inherited from ${cell.sourceMachineGroupName} · ${what}`
}
