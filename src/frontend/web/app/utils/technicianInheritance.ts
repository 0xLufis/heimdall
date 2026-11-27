import type { TechnicianRule, ShiftAbsenceRecord } from '~/types/maintenance'
import { absenceState } from './absences'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/** A suggestion's source in the current language (`tickets.new.source.*`). */
const tr = (key: 'none' | 'technology' | 'machine' | 'line' | 'machineOverride' | 'technologyRule', tech?: string) =>
  translate(currentAppLocale(), `tickets.new.source.${key}`, { tech })

export interface ResolvedTechnician {
  technicianId: string
  technicianName: string
  technicianEmail?: string
  source: 'technology_rule' | 'machine_override' | 'complete_machine_dedication' | 'group_rule' | 'default'
  sourceLabel: string
  isAbsent?: boolean
  absenceReason?: string
  backupTechnicianName?: string
  /** User id of the absence's backup, when the absence names one. */
  backupTechnicianId?: string
}

export interface PreferredTechnicianOptions {
  prioritizeTechnology?: boolean
  technology?: string
}

export function resolvePreferredTechnician(
  machineId: string | undefined,
  machineType: string | undefined,
  groupId: string | undefined,
  rules: TechnicianRule[],
  absences: ShiftAbsenceRecord[],
  options?: PreferredTechnicianOptions | boolean
): ResolvedTechnician | null {
  const prioritizeTech = typeof options === 'boolean' ? options : !!options?.prioritizeTechnology
  const effectiveTech = (typeof options === 'object' && options?.technology) ? options.technology : machineType

  let resolved: TechnicianRule | undefined
  let source: ResolvedTechnician['source'] = 'default'
  let sourceLabel = tr('none')

  if (prioritizeTech) {
    // 1. Technology dedication primarily
    if (effectiveTech) {
      resolved = rules.find(r => r.scopeType === 'technology' && (r.targetId || '').toLowerCase() === effectiveTech.toLowerCase())
      if (resolved) {
        source = 'technology_rule'
        sourceLabel = tr('technology', effectiveTech)
      }
    }

    // 2. Complete machine dedication / override
    if (!resolved && machineId) {
      resolved = rules.find(r => r.scopeType === 'machine' && r.targetId === machineId)
      if (resolved) {
        source = 'machine_override'
        sourceLabel = tr('machine')
      }
    }

    // 3. Group / Line rule
    if (!resolved && groupId) {
      resolved = rules.find(r => r.scopeType === 'group' && r.targetId === groupId)
      if (resolved) {
        source = 'group_rule'
        sourceLabel = tr('line')
      }
    }
  } else {
    // 1. Machine-level override (most specific)
    if (machineId) {
      resolved = rules.find(r => r.scopeType === 'machine' && r.targetId === machineId)
      if (resolved) {
        source = 'machine_override'
        sourceLabel = tr('machineOverride')
      }
    }

    // 2. Group / Line rule
    if (!resolved && groupId) {
      resolved = rules.find(r => r.scopeType === 'group' && r.targetId === groupId)
      if (resolved) {
        source = 'group_rule'
        sourceLabel = tr('line')
      }
    }

    // 3. Technology / MachineType rule
    if (!resolved && effectiveTech) {
      resolved = rules.find(r => r.scopeType === 'technology' && (r.targetId || '').toLowerCase() === effectiveTech.toLowerCase())
      if (resolved) {
        source = 'technology_rule'
        sourceLabel = tr('technologyRule', effectiveTech)
      }
    }
  }

  if (!resolved) return null

  // Check shift absences: only one that is current now (an ended or future absence does not reroute).
  const absence = absences.find(
    a => absenceState(a) === 'current' && (a.technicianId === resolved!.technicianId || a.technicianName === resolved!.technicianName)
  )

  return {
    technicianId: resolved.technicianId,
    technicianName: resolved.technicianName,
    technicianEmail: resolved.technicianEmail,
    source,
    sourceLabel,
    isAbsent: !!absence,
    absenceReason: absence?.reason,
    backupTechnicianName: absence?.backupTechnicianName ?? resolved.backupTechnicianName,
    ...(absence?.backupTechnicianId ? { backupTechnicianId: absence.backupTechnicianId } : {})
  }
}
