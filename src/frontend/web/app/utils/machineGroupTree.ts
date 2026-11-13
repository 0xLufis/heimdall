import type { MachineGroup, MachineGroupType } from '~/types/maintenance'

/** Group types of the backend `MachineGroupType` enum, in hierarchy order. */
export const MACHINE_GROUP_TYPES: readonly MachineGroupType[] = [
  'BusinessUnit', 'Project', 'Line', 'SubLine', 'Machine', 'Technological', 'Customer', 'Manual'
]

/** Sub-groups per parent id, each list sorted by name. */
export function groupChildrenByParent(groups: readonly MachineGroup[]): Map<string, MachineGroup[]> {
  const map = new Map<string, MachineGroup[]>()
  for (const g of groups) {
    if (!g.parentId) continue
    const list = map.get(g.parentId) ?? []
    list.push(g)
    map.set(g.parentId, list)
  }
  for (const list of map.values()) list.sort((a, b) => a.name.localeCompare(b.name))
  return map
}

/**
 * Tree roots: groups without a parent, or whose parent is not in the list (deleted or not visible
 * to the caller), so a group with a dangling parent stays reachable.
 */
export function rootMachineGroups(groups: readonly MachineGroup[]): MachineGroup[] {
  const ids = new Set(groups.map(g => g.id))
  return groups.filter(g => !g.parentId || !ids.has(g.parentId)).sort((a, b) => a.name.localeCompare(b.name))
}

/** Ids of a group and everything below it (cycle-safe). */
export function machineGroupSubtreeIds(groups: readonly MachineGroup[], rootId: string | null | undefined): Set<string> {
  const result = new Set<string>()
  if (!rootId) return result
  const byParent = groupChildrenByParent(groups)
  const queue = [rootId]
  while (queue.length > 0) {
    const id = queue.pop()!
    if (result.has(id)) continue
    result.add(id)
    for (const child of byParent.get(id) ?? []) queue.push(child.id)
  }
  return result
}

/**
 * Machine types to offer for a group: the types of the real machines (backend `Machine.machineType`)
 * plus any type a group already carries, sorted. Replaces a hard-coded list that matched no fleet.
 */
export function machineTypeOptions(machines: ReadonlyArray<{ machineType?: string | null }>, groups: readonly MachineGroup[] = []): string[] {
  const types = new Set<string>()
  for (const m of machines) if (m.machineType && m.machineType.trim()) types.add(m.machineType.trim())
  for (const g of groups) for (const t of g.machineTypes ?? []) if (t && t.trim()) types.add(t.trim())
  return [...types].sort((a, b) => a.localeCompare(b))
}
