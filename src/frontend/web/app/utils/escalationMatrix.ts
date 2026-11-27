/**
 * Escalation matrix: types of the backend's `/api/v1/escalations` resources and the pure logic of the matrix
 * editor and the escalation views - validation (mirrors `EscalationMatrixValidator` in
 * `src/shared/Heimdall.Shared/Escalations`), level editing, ladder scaling, diffs between versions, countdowns.
 *
 * The clock of the matrix is the time since the ticket was created; a level is reached once its threshold
 * passed while the ticket is unresolved. Line stop overrides the priority rows while its row is enabled.
 */

import { enumLabel } from './enumLabels'
import { currentAppLocale, hasMessage, translate, type MessageKey } from '~/composables/useAppI18n'
import { HEIMDALL_ROLES, ROLE_LABELS, isKnownRole, normalizeRole, type HeimdallRole } from '../../shared/roles'
import { localizedRoleLabel } from './roleDisplay'

/** A message of the current language (`tickets.*`); the English constants below stay for code that matches on them. */
const tr = (key: MessageKey, params?: Record<string, string | number>) => translate(currentAppLocale(), key, params)
/** A label from a message map (`tickets.escalation.row`), else `fallback` for a value this build does not know. */
const mapped = (prefix: string, value: string | null | undefined, fallback: string) =>
  value && hasMessage(`${prefix}.${value}`) ? translate(currentAppLocale(), `${prefix}.${value}`) : fallback

export const ROW_KEYS = ['LineStop', 'Critical', 'High', 'Medium', 'Low'] as const
export type RowKey = (typeof ROW_KEYS)[number]

export const ROW_LABELS: Record<RowKey, string> = {
  LineStop: 'Line stop',
  Critical: 'Critical',
  High: 'High',
  Medium: 'Medium',
  Low: 'Low'
}

export const ROW_HINTS: Record<RowKey, string> = {
  LineStop: 'Any priority while the line is stopped (overrides the priority rows)',
  Critical: 'Priority Critical',
  High: 'Priority High',
  Medium: 'Priority Medium (and unknown priorities)',
  Low: 'Priority Low'
}

export const TARGET_KINDS = ['DedicatedEngineer', 'PersonnelGroup', 'User', 'Role', 'External'] as const
export type TargetKind = (typeof TARGET_KINDS)[number]

export const TARGET_KIND_LABELS: Record<TargetKind, string> = {
  DedicatedEngineer: 'Responsible engineer',
  PersonnelGroup: 'Personnel group',
  User: 'Specific user',
  Role: 'Everyone with a role',
  External: 'External contact'
}

export const HANDOVER_MODES = ['Notification', 'HandOff', 'ParallelWork'] as const
export type HandoverMode = (typeof HANDOVER_MODES)[number]

export const HANDOVER_LABELS: Record<HandoverMode, string> = {
  Notification: 'Notify',
  HandOff: 'Hand off',
  ParallelWork: 'Work in parallel'
}

/** Label of a handover mode in the current language, also for a value this build does not know yet. */
export function handoverLabel(mode: string | null | undefined): string {
  return mapped('tickets.escalation.handover', mode, HANDOVER_LABELS[mode as HandoverMode] ?? enumLabel(mode))
}

/** Hint of a handover mode in the current language. */
export function handoverHint(mode: string | null | undefined): string {
  return mapped('tickets.escalation.handoverHint', mode, HANDOVER_HINTS[mode as HandoverMode] ?? '')
}

/** Hint under a matrix row's label (`escalations.rowHint`) in the current language. */
export function rowHint(key: string | null | undefined): string {
  return mapped('escalations.rowHint', key, ROW_HINTS[key as RowKey] ?? '')
}

/** Label of a matrix row (`LineStop` → "Line stop" / "Sorleállás") in the current language. */
export function rowLabel(key: string | null | undefined): string {
  return mapped('tickets.escalation.row', key, ROW_LABELS[key as RowKey] ?? key ?? '')
}

/** Label of an escalation's source (`Matrix`, `Manual`, ...) in the current language. */
export function sourceLabel(source: string | null | undefined): string {
  return mapped('tickets.escalation.source', source, SOURCE_LABELS[source ?? ''] ?? source ?? '')
}

/**
 * Who escalated, for display: a person's name as recorded, or for an automatic escalation
 * (`System:EscalationMatrix`, `System:AutoCollisionRule`) "automatic, Escalation matrix".
 */
export function escalationActorLabel(actor: string | null | undefined): string {
  const value = (actor ?? '').trim()
  const system = /^System:(.+)$/i.exec(value)
  return system ? tr('tickets.escalation.automaticActor', { source: mapped('tickets.escalation.systemActor', system[1], enumLabel(system[1])) }) : value
}

export const HANDOVER_HINTS: Record<HandoverMode, string> = {
  Notification: 'The target is informed; the current assignee keeps the ticket',
  HandOff: 'The target takes the ticket over',
  ParallelWork: 'The target joins and works alongside the assignee'
}

export const MIN_LEVELS = 1
export const MAX_LEVELS = 5
export const MAX_LEVEL_NAME_LENGTH = 64
export const MAX_TARGET_VALUE_LENGTH = 255
export const MAX_THRESHOLD_MINUTES = 30 * 24 * 60
export const MAX_CHANGE_NOTE_LENGTH = 500

/** Roles a Role target may name (`HeimdallRoles.All`). */
export const KNOWN_ROLES = [
  'system_admin', 'heimdall_admin', 'admin', 'plant_director', 'it_admin', 'it_site_admin', 'engineering_admin',
  'plant_engineering_manager', 'senior_engineering_manager', 'group_leader', 'shift_leader', 'lead_engineer',
  'controls_engineer', 'engineer', 'technician', 'operative_planner', 'operator', 'manager', 'user'
] as const

export interface EscalationTarget {
  kind: TargetKind | string
  value?: string | null
  label?: string | null
}

export interface EscalationCell {
  levelId: string
  enabled: boolean
  thresholdMinutes: number
  target: EscalationTarget
  handover: HandoverMode | string
}

export interface EscalationRow {
  key: RowKey | string
  enabled: boolean
  cells: EscalationCell[]
}

export interface EscalationLevel {
  id: string
  name: string
  description?: string | null
}

export interface EscalationMatrix {
  levels: EscalationLevel[]
  rows: EscalationRow[]
  suspendWhilePending: boolean
}

export interface MatrixIssue {
  path: string
  message: string
  rowKey?: string | null
  levelId?: string | null
}

export interface MatrixValidation {
  errors: MatrixIssue[]
  warnings: MatrixIssue[]
}

export interface MatrixDocument {
  organizationKey: string
  version: number
  inherited: boolean
  inheritedFrom?: string | null
  ownVersion: number
  updatedAt?: string | null
  updatedBy?: string | null
  changeNote?: string | null
  definition: EscalationMatrix
  runnerLastRunAt?: string | null
}

export interface MatrixResponse {
  matrix: MatrixDocument
  canEdit: boolean
  validation: MatrixValidation
}

export interface MatrixVersionSummary {
  version: number
  createdAt: string
  createdBy?: string | null
  changeNote?: string | null
  restoredFromVersion?: number | null
  current: boolean
}

export interface MatrixVersionDetail extends Omit<MatrixVersionSummary, 'current'> {
  definition: EscalationMatrix
}

export interface EscalationRecipient { id: string; name: string }

export interface TicketEscalationStep {
  level: number
  levelId: string
  name: string
  enabled: boolean
  thresholdMinutes: number
  dueAt: string
  due: boolean
  reached: boolean
  reachedAt?: string | null
  current: boolean
  targetKind: string
  targetValue?: string | null
  targetLabel: string
  handover: string
  recipients: EscalationRecipient[]
}

export interface TicketEscalationHistoryEntry {
  id: string
  action: 'Escalated' | 'Deescalated' | 'Closed' | string
  source: 'Matrix' | 'Manual' | 'Rule' | 'Lua' | string
  level: number
  levelName?: string | null
  rowKey?: string | null
  thresholdMinutes?: number | null
  targetKind?: string | null
  targetLabel?: string | null
  recipients: EscalationRecipient[]
  handover: string
  reason?: string | null
  actor?: string | null
  occurredAt: string
}

export interface TicketEscalationState {
  ticketId: string
  ticketNumber?: string | null
  title: string
  status: string
  priority: string
  isLineStop: boolean
  stationId?: string | null
  stationName?: string | null
  createdAt: string
  isEscalated: boolean
  level: number
  levelName?: string | null
  levelReachedAt?: string | null
  escalatedAt?: string | null
  escalatedBy?: string | null
  reason?: string | null
  target?: string | null
  handover: string
  source?: string | null
  /** The current level is acknowledged; `acknowledgedLevel`/`By`/`At` are the last acknowledgement. */
  acknowledged?: boolean
  acknowledgedLevel?: number | null
  acknowledgedBy?: string | null
  acknowledgedAt?: string | null
  rowKey: string
  resolved: boolean
  suspended: boolean
  nextLevel?: number | null
  nextLevelName?: string | null
  nextDueAt?: string | null
  nextTarget?: string | null
  matrixVersion: number
  ladder: TicketEscalationStep[]
  history: TicketEscalationHistoryEntry[]
}

export interface EscalationOverview {
  generatedAt: string
  days: number
  levels: { level: number; name: string; active: number }[]
  active: TicketEscalationState[]
  kpis: {
    activeTotal: number
    activeAutomatic: number
    activeManual: number
    nextLevelWithinHour: number
    reachedInWindow: number
    closedInWindow: number
    meanMinutesToDeescalate: number | null
  }
  /** IANA zone the timeline days are calendar days of (the organisation's; UTC by default). */
  timeZone?: string
  /** `start` / `end`: the instants the day begins and ends (exclusive); 23 or 25 hours apart across a daylight-saving change. */
  timeline: { date: string; start?: string; end?: string; perLevel: number[]; automatic: number; manual: number }[]
  runnerLastRunAt?: string | null
  matrixVersion: number
}

export interface DirectoryEntry { id: string; name: string; detail?: string | null }
export interface EscalationDirectory { groups: DirectoryEntry[]; users: DirectoryEntry[]; roles: DirectoryEntry[] }

// ─── Formatting ────────────────────────────────────────────────────────────────

/** "45 min", "2 h", "1 h 30 min", "2 d", "1 d 4 h". */
export function formatMinutes(minutes: number): string {
  const m = Math.max(0, Math.round(minutes))
  if (m < 60) return tr('tickets.duration.minutes', { m })
  if (m < 1440) {
    const h = Math.floor(m / 60)
    const rest = m % 60
    return rest ? tr('tickets.duration.hoursMinutes', { h, m: rest }) : tr('tickets.duration.hours', { h })
  }
  const d = Math.floor(m / 1440)
  const h = Math.floor((m % 1440) / 60)
  return h ? tr('tickets.duration.daysHours', { d, h }) : tr('tickets.duration.days', { d })
}

/**
 * Minutes from what an editor typed: a number (minutes) or units like "90m", "1.5h", "2h 30m", "1d 4h".
 * Null when unreadable.
 */
export function parseDuration(input: string | number): number | null {
  if (typeof input === 'number') return Number.isFinite(input) ? Math.round(input) : null
  const text = input.trim().toLowerCase()
  if (!text) return null
  if (/^\d+(\.\d+)?$/.test(text)) return Math.round(Number(text))
  const re = /(\d+(?:\.\d+)?)\s*(d|days?|h|hrs?|hours?|m|mins?|minutes?)\b/g
  let total = 0
  let matched = ''
  for (const m of text.matchAll(re)) {
    const n = Number(m[1])
    const unit = m[2]![0]
    total += unit === 'd' ? n * 1440 : unit === 'h' ? n * 60 : n
    matched += m[0]
  }
  if (!matched || text.replace(re, '').trim() !== '') return null
  return Math.round(total)
}

/** Live countdown text to an ISO due time: "in 12 min", "in 1 h 5 min", "due now", "overdue 3 min". */
export function countdown(dueAt: string | null | undefined, now: number = Date.now()): { text: string; overdue: boolean; minutes: number | null } {
  if (!dueAt) return { text: '', overdue: false, minutes: null }
  const ms = new Date(dueAt).getTime() - now
  if (!Number.isFinite(ms)) return { text: '', overdue: false, minutes: null }
  const minutes = ms / 60_000
  if (Math.abs(minutes) < 1) return { text: tr('tickets.escalation.dueNow'), overdue: minutes < 0, minutes }
  return minutes > 0
    ? { text: tr('tickets.escalation.dueIn', { duration: formatMinutes(minutes) }), overdue: false, minutes }
    : { text: tr('tickets.escalation.overdueBy', { duration: formatMinutes(-minutes) }), overdue: true, minutes }
}

/** "for 25 min" since an ISO time. */
export function durationSince(iso: string | null | undefined, now: number = Date.now()): string {
  if (!iso) return ''
  const ms = now - new Date(iso).getTime()
  return Number.isFinite(ms) ? formatMinutes(ms / 60_000) : ''
}

/** The label a cell's target shows before it is resolved to people, in the current language. */
export function targetLabel(target: EscalationTarget | null | undefined): string {
  if (!target) return tr('tickets.escalation.target.unassigned')
  const label = target.label?.trim() || null
  switch (target.kind) {
    case 'DedicatedEngineer': return tr('tickets.escalation.target.responsibleEngineer')
    case 'PersonnelGroup': return label ?? (target.value ? tr('tickets.escalation.target.group') : tr('tickets.escalation.target.chooseGroup'))
    case 'User': return label ?? target.value ?? tr('tickets.escalation.target.chooseUser')
    case 'Role': return target.value ? (localizedTargetLabel('Role', target.value, label) || roleName(target.value)) : label ?? tr('tickets.escalation.target.chooseRole')
    case 'External': return target.value?.trim() || label || tr('tickets.escalation.target.externalContact')
    default: return label ?? target.value ?? tr('tickets.escalation.target.unassigned')
  }
}

/** A role code as words, for a role this build does not know (`shift_leader` → "Shift Leader"). */
export function roleName(role: string): string {
  return role.split('_').map(w => w.charAt(0).toUpperCase() + w.slice(1)).join(' ')
}

/** Whether `label` is one of the English default names the server or the matrix editor gives a role target. */
function isDefaultRoleLabel(role: HeimdallRole, label: string): boolean {
  const l = label.trim().toLowerCase()
  return l === ROLE_LABELS[role].toLowerCase() || l === roleName(role).toLowerCase() || l === `role ${role}`
}

/**
 * The label of a resolved escalation target as the server sends it (`targetKind`, `targetValue`, `targetLabel` of a
 * ladder step or history entry), in the current language where the label is a default the server composed rather
 * than a name someone typed: a role target whose label is the role's English name ("Shift leader", "Plant
 * director", "Role manager") shows the role's translated name, the responsible-engineer target its translated label.
 * Group, user and external names, and any custom label, stay as stored. A history entry has no `targetValue`; its
 * role is recognised from the label.
 */
export function localizedTargetLabel(kind: string | null | undefined, value: string | null | undefined, label: string | null | undefined): string {
  const text = label?.trim() ?? ''
  // English shows the label as the server composed it ("Shift leader", not the catalogue's "Shift Leader").
  if (text && currentAppLocale() === 'en') return text
  if (kind === 'DedicatedEngineer' && (!text || /^responsible engineer( \(dedications\))?$/i.test(text))) {
    return tr('tickets.escalation.target.responsibleEngineer')
  }
  if (/^responsible engineer \(no station on the ticket\)$/i.test(text)) return tr('tickets.escalation.target.responsibleEngineerNoStation')
  if (/^responsible engineer \(no dedication for the station\)$/i.test(text)) return tr('tickets.escalation.target.responsibleEngineerNoDedication')
  const named = /^responsible (engineer|team): (.+)$/i.exec(text)
  if (named) return tr(named[1]!.toLowerCase() === 'team' ? 'tickets.escalation.target.responsibleTeamNamed' : 'tickets.escalation.target.responsibleEngineerNamed', { name: named[2]! })
  if (kind === 'Role') {
    const code = normalizeRole(value)
    if (isKnownRole(code) && (!text || isDefaultRoleLabel(code, text))) return localizedRoleLabel(code)
    if (!code && text) {
      const byLabel = HEIMDALL_ROLES.find(r => isDefaultRoleLabel(r, text))
      if (byLabel) return localizedRoleLabel(byLabel)
    }
  }
  return text
}

/**
 * A target label stored as text without its kind (`ticket.escalationTarget`, `state.target`), in the current
 * language when it is a default the server composed (a role's English name, the responsible-engineer label); any
 * other text as stored.
 */
export function localizedStoredTargetLabel(text: string | null | undefined): string {
  const value = text?.trim() ?? ''
  if (!value) return ''
  if (/^responsible engineer( \(dedications\))?$/i.test(value)) return tr('tickets.escalation.target.responsibleEngineer')
  return localizedTargetLabel(/^responsible engineer/i.test(value) ? 'DedicatedEngineer' : 'Role', null, value) || value
}

// ─── Structure ─────────────────────────────────────────────────────────────────

export function cloneMatrix(matrix: EscalationMatrix): EscalationMatrix {
  return JSON.parse(JSON.stringify(matrix)) as EscalationMatrix
}

/** A cell for a level that has none yet (disabled, so adding a level changes nothing until it is filled in). */
export function emptyCell(levelId: string, thresholdMinutes = 0): EscalationCell {
  return { levelId, enabled: false, thresholdMinutes, target: { kind: 'DedicatedEngineer', value: null, label: null }, handover: 'Notification' }
}

/** Same gap filling as the backend's `Normalize`: every known row, one cell per level, rows in canonical order. */
export function normalizeMatrix(matrix: EscalationMatrix): EscalationMatrix {
  const rows: EscalationRow[] = ROW_KEYS.map((key) => {
    const row = matrix.rows.find(r => r.key === key) ?? { key, enabled: false, cells: [] }
    return {
      ...row,
      key,
      cells: matrix.levels.map(l => row.cells.find(c => c.levelId === l.id) ?? emptyCell(l.id))
        .map(c => ({ ...c, target: c.target ?? { kind: 'DedicatedEngineer' } }))
    }
  })
  rows.push(...matrix.rows.filter(r => !(ROW_KEYS as readonly string[]).includes(r.key)))
  return { ...matrix, rows }
}

/** The cell of a row for a level id. */
export function cellOf(matrix: EscalationMatrix, rowKey: string, levelId: string): EscalationCell | undefined {
  return matrix.rows.find(r => r.key === rowKey)?.cells.find(c => c.levelId === levelId)
}

/** A level id not used yet ("l5", or "l5b" when taken). */
export function nextLevelId(matrix: EscalationMatrix): string {
  const used = new Set(matrix.levels.map(l => l.id))
  for (let n = matrix.levels.length + 1; n < 100; n++) {
    if (!used.has(`l${n}`)) return `l${n}`
  }
  let i = 0
  while (used.has(`lx${i}`)) i++
  return `lx${i}`
}

/** Adds a level at the end (disabled cells, thresholds after the row's last one). Null when at the maximum. */
export function addLevel(matrix: EscalationMatrix, name?: string): EscalationMatrix | null {
  if (matrix.levels.length >= MAX_LEVELS) return null
  const next = cloneMatrix(matrix)
  const id = nextLevelId(next)
  next.levels.push({ id, name: name?.trim() || `Level ${next.levels.length + 1}`, description: null })
  for (const row of next.rows) {
    const last = Math.max(0, ...row.cells.filter(c => c.enabled).map(c => c.thresholdMinutes))
    row.cells.push(emptyCell(id, last > 0 ? last * 2 : 60))
  }
  return next
}

/** Removes a level and its cells. Null when it is the last one. */
export function removeLevel(matrix: EscalationMatrix, levelId: string): EscalationMatrix | null {
  if (matrix.levels.length <= MIN_LEVELS) return null
  const next = cloneMatrix(matrix)
  next.levels = next.levels.filter(l => l.id !== levelId)
  for (const row of next.rows) row.cells = row.cells.filter(c => c.levelId !== levelId)
  return next
}

/** Moves a level one step left (-1) or right (+1); cells follow (rows keep level order). */
export function moveLevel(matrix: EscalationMatrix, levelId: string, direction: -1 | 1): EscalationMatrix {
  const next = cloneMatrix(matrix)
  const index = next.levels.findIndex(l => l.id === levelId)
  const target = index + direction
  if (index < 0 || target < 0 || target >= next.levels.length) return next
  const [level] = next.levels.splice(index, 1)
  next.levels.splice(target, 0, level!)
  const order = next.levels.map(l => l.id)
  for (const row of next.rows) row.cells.sort((a, b) => order.indexOf(a.levelId) - order.indexOf(b.levelId))
  return next
}

export function renameLevel(matrix: EscalationMatrix, levelId: string, name: string): EscalationMatrix {
  const next = cloneMatrix(matrix)
  const level = next.levels.find(l => l.id === levelId)
  if (level) level.name = name
  return next
}

/** Replaces one cell. */
export function updateCell(matrix: EscalationMatrix, rowKey: string, levelId: string, patch: Partial<EscalationCell>): EscalationMatrix {
  const next = cloneMatrix(matrix)
  const row = next.rows.find(r => r.key === rowKey)
  if (!row) return next
  const index = row.cells.findIndex(c => c.levelId === levelId)
  const base = index >= 0 ? row.cells[index]! : emptyCell(levelId)
  const cell = { ...base, ...patch, target: { ...base.target, ...(patch.target ?? {}) } }
  if (index >= 0) row.cells[index] = cell
  else row.cells.push(cell)
  return next
}

export function setRowEnabled(matrix: EscalationMatrix, rowKey: string, enabled: boolean): EscalationMatrix {
  const next = cloneMatrix(matrix)
  const row = next.rows.find(r => r.key === rowKey)
  if (row) row.enabled = enabled
  return next
}

/** Whether two matrices differ (the unsaved-changes guard). */
export function matricesEqual(a: EscalationMatrix | null | undefined, b: EscalationMatrix | null | undefined): boolean {
  if (!a || !b) return a === b
  return JSON.stringify(normalizeMatrix(a)) === JSON.stringify(normalizeMatrix(b))
}

// ─── Validation (mirrors EscalationMatrixValidator) ───────────────────────────

const LEVEL_ID = /^[A-Za-z0-9_-]+$/

export function validateMatrix(matrix: EscalationMatrix | null | undefined): MatrixValidation {
  const errors: MatrixIssue[] = []
  const warnings: MatrixIssue[] = []
  if (!matrix) return { errors: [{ path: 'matrix', message: tr('escalations.validation.missing') }], warnings }

  if (matrix.levels.length < MIN_LEVELS) errors.push({ path: 'levels', message: tr('escalations.validation.atLeastOneLevel') })
  if (matrix.levels.length > MAX_LEVELS) errors.push({ path: 'levels', message: tr('escalations.validation.atMostLevels', { max: MAX_LEVELS }) })

  const ids = new Set<string>()
  const names = new Set<string>()
  matrix.levels.forEach((level, i) => {
    const path = `levels[${i}]`
    if (!level.id || level.id.length > 32 || !LEVEL_ID.test(level.id)) {
      errors.push({ path: `${path}.id`, message: tr('escalations.validation.levelId', { level: i + 1 }), levelId: level.id })
    } else if (ids.has(level.id)) {
      errors.push({ path: `${path}.id`, message: tr('escalations.validation.levelIdRepeated', { level: i + 1, id: level.id }), levelId: level.id })
    } else {
      ids.add(level.id)
    }
    const name = (level.name ?? '').trim()
    if (!name) errors.push({ path: `${path}.name`, message: tr('escalations.validation.levelName', { level: i + 1 }), levelId: level.id })
    else if (name.length > MAX_LEVEL_NAME_LENGTH) errors.push({ path: `${path}.name`, message: tr('escalations.validation.levelNameLong', { level: i + 1, max: MAX_LEVEL_NAME_LENGTH }), levelId: level.id })
    else if (names.has(name.toLowerCase())) errors.push({ path: `${path}.name`, message: tr('escalations.validation.levelNameTaken', { level: i + 1, name }), levelId: level.id })
    else names.add(name.toLowerCase())
  })

  const seen = new Set<string>()
  for (const row of matrix.rows) {
    const rowPath = `rows.${row.key}`
    const label = rowLabel(row.key)
    if (!(ROW_KEYS as readonly string[]).includes(row.key)) {
      errors.push({ path: rowPath, message: tr('escalations.validation.unknownRow', { row: row.key, rows: ROW_KEYS.join(', ') }), rowKey: row.key })
      continue
    }
    if (seen.has(row.key)) {
      errors.push({ path: rowPath, message: tr('escalations.validation.rowTwice', { row: label }), rowKey: row.key })
      continue
    }
    seen.add(row.key)

    for (const cell of row.cells.filter(c => !ids.has(c.levelId))) {
      errors.push({ path: `${rowPath}.cells.${cell.levelId}`, message: tr('escalations.validation.unknownLevel', { row: label, level: cell.levelId }), rowKey: row.key, levelId: cell.levelId })
    }

    let previous: number | null = null
    let previousName = ''
    let enabledCells = 0
    matrix.levels.forEach((level, i) => {
      const cell = row.cells.find(c => c.levelId === level.id)
      if (!cell || !cell.enabled) return
      enabledCells++
      const cellPath = `${rowPath}.cells.${level.id}`
      const where = `${label} L${i + 1}`
      const t = cell.thresholdMinutes
      if (!Number.isFinite(t) || !Number.isInteger(t) || t < 0 || t > MAX_THRESHOLD_MINUTES) {
        errors.push({ path: `${cellPath}.thresholdMinutes`, message: tr('escalations.validation.thresholdRange', { where }), rowKey: row.key, levelId: level.id })
      } else if (previous !== null && t <= previous) {
        errors.push({ path: `${cellPath}.thresholdMinutes`, message: tr('escalations.validation.thresholdOrder', { where, minutes: t, previous: previousName, previousMinutes: previous }), rowKey: row.key, levelId: level.id })
      }
      if (Number.isFinite(t)) previous = Math.max(previous ?? Number.MIN_SAFE_INTEGER, t)
      previousName = `L${i + 1}`

      const target = cell.target ?? { kind: 'DedicatedEngineer' }
      if (!(TARGET_KINDS as readonly string[]).includes(target.kind)) {
        errors.push({ path: `${cellPath}.target.kind`, message: tr('escalations.validation.unknownKind', { where, kind: target.kind }), rowKey: row.key, levelId: level.id })
      } else if (target.kind !== 'DedicatedEngineer') {
        const value = (target.value ?? '').trim()
        const choose: MessageKey = target.kind === 'PersonnelGroup' ? 'escalations.validation.chooseGroup' : target.kind === 'User' ? 'escalations.validation.chooseUser' : target.kind === 'Role' ? 'escalations.validation.chooseRole' : 'escalations.validation.chooseContact'
        if (!value) errors.push({ path: `${cellPath}.target.value`, message: tr(choose, { where }), rowKey: row.key, levelId: level.id })
        else if (value.length > MAX_TARGET_VALUE_LENGTH) errors.push({ path: `${cellPath}.target.value`, message: tr('escalations.validation.targetLong', { where, max: MAX_TARGET_VALUE_LENGTH }), rowKey: row.key, levelId: level.id })
        else if (target.kind === 'Role' && !(KNOWN_ROLES as readonly string[]).includes(value)) errors.push({ path: `${cellPath}.target.value`, message: tr('escalations.validation.notARole', { where, value }), rowKey: row.key, levelId: level.id })
      }
      if (!(HANDOVER_MODES as readonly string[]).includes(cell.handover)) {
        errors.push({ path: `${cellPath}.handover`, message: tr('escalations.validation.handover', { where }), rowKey: row.key, levelId: level.id })
      }
    })
    if (row.enabled && enabledCells === 0) {
      warnings.push({ path: rowPath, message: tr('escalations.validation.rowNoLevel', { row: label }), rowKey: row.key })
    }
  }
  for (const key of ROW_KEYS.filter(k => !seen.has(k))) {
    errors.push({ path: `rows.${key}`, message: tr('escalations.validation.rowMissing', { row: rowLabel(key) }), rowKey: key })
  }

  const lineStop = matrix.rows.find(r => r.key === 'LineStop')
  const critical = matrix.rows.find(r => r.key === 'Critical')
  if (lineStop?.enabled && critical?.enabled) {
    matrix.levels.forEach((level, i) => {
      const a = lineStop.cells.find(c => c.levelId === level.id)
      const b = critical.cells.find(c => c.levelId === level.id)
      if (a?.enabled && b?.enabled && a.thresholdMinutes > b.thresholdMinutes) {
        warnings.push({ path: `rows.LineStop.cells.${level.id}.thresholdMinutes`, message: tr('escalations.validation.lineStopLater', { level: i + 1, lineStop: a.thresholdMinutes, critical: b.thresholdMinutes }), rowKey: 'LineStop', levelId: level.id })
      }
    })
  }
  matrix.levels.forEach((level, i) => {
    if (!matrix.rows.some(r => r.enabled && r.cells.some(c => c.levelId === level.id && c.enabled))) {
      warnings.push({ path: `levels[${i}]`, message: tr('escalations.validation.levelUnused', { level: i + 1, name: level.name }), levelId: level.id })
    }
  })
  return { errors, warnings }
}

/** The issues of one cell (for the inline markers). */
export function cellIssues(validation: MatrixValidation, rowKey: string, levelId: string): { errors: MatrixIssue[]; warnings: MatrixIssue[] } {
  const prefix = `rows.${rowKey}.cells.${levelId}`
  return {
    errors: validation.errors.filter(e => e.path.startsWith(prefix)),
    warnings: validation.warnings.filter(e => e.path.startsWith(prefix))
  }
}

// ─── Ladder scale ──────────────────────────────────────────────────────────────

export interface LadderTick { minutes: number; percent: number; label: string }
export interface LadderStepPosition { level: number; levelId: string; minutes: number; percent: number }

const NICE_STEPS = [5, 10, 15, 30, 60, 120, 240, 360, 720, 1440, 2880, 4320, 10080, 20160, 43200]

/**
 * Positions of a row's enabled levels on a linear time axis from creation (0) to a rounded-up end, plus
 * 3-6 evenly spaced ticks at round durations. The end leaves room after the last level so its marker and
 * label stay inside the track. `domainMinutes` forces a shared end (to compare rows on one scale).
 */
/** Tick labels closer than this (percent of the track) to a level marker are left out. */
export const LADDER_LABEL_CLEARANCE_PCT = 7

export function ladderScale(thresholds: { level: number; levelId: string; minutes: number }[], domainMinutes?: number): { end: number; steps: LadderStepPosition[]; ticks: LadderTick[] } {
  const last = Math.max(0, ...thresholds.map(t => t.minutes))
  const wanted = Math.max(domainMinutes ?? 0, last * 1.12, 15)
  const step = NICE_STEPS.find(s => wanted / s <= 6) ?? Math.ceil(wanted / 6)
  const end = Math.ceil(wanted / step) * step
  const pct = (m: number) => Math.round((Math.min(m, end) / end) * 10_000) / 100
  const steps = thresholds.map(t => ({ ...t, percent: pct(t.minutes) }))
  const ticks: LadderTick[] = []
  for (let m = 0; m <= end + 1e-9; m += step) {
    const percent = pct(m)
    // A level marker prints its own time under it: a tick label next to it would overprint ("15 min" twice).
    const nearStep = m > 0 && steps.some(s => Math.abs(s.percent - percent) < LADDER_LABEL_CLEARANCE_PCT)
    ticks.push({ minutes: m, percent, label: m === 0 ? '0' : nearStep ? '' : formatMinutes(m) })
  }
  return { end, steps, ticks }
}

/** The enabled thresholds of a row, in level order. */
export function rowThresholds(matrix: EscalationMatrix, rowKey: string): { level: number; levelId: string; minutes: number }[] {
  const row = matrix.rows.find(r => r.key === rowKey)
  if (!row || !row.enabled) return []
  return matrix.levels.flatMap((level, i) => {
    const cell = row.cells.find(c => c.levelId === level.id)
    return cell?.enabled ? [{ level: i + 1, levelId: level.id, minutes: cell.thresholdMinutes }] : []
  })
}

/** Elapsed position of "now" on a scale (clamped), for the ticket ladder. */
export function elapsedPercent(createdAt: string, end: number, now: number = Date.now()): number {
  const minutes = (now - new Date(createdAt).getTime()) / 60_000
  if (!Number.isFinite(minutes) || end <= 0) return 0
  return Math.round(Math.min(100, Math.max(0, (minutes / end) * 100)) * 100) / 100
}

// ─── Diff ──────────────────────────────────────────────────────────────────────

export interface MatrixChange { kind: 'level' | 'row' | 'cell' | 'setting'; text: string }

function describeCell(cell: EscalationCell | undefined): string {
  if (!cell || !cell.enabled) return tr('escalations.common.off')
  return `${formatMinutes(cell.thresholdMinutes)} → ${targetLabel(cell.target)} (${handoverLabel(cell.handover)})`
}

/** What changed from `before` to `after`, readable ("Critical L2: 30 min → … became 20 min → …"). */
export function diffMatrices(before: EscalationMatrix, after: EscalationMatrix): MatrixChange[] {
  const changes: MatrixChange[] = []
  const a = normalizeMatrix(before)
  const b = normalizeMatrix(after)
  const beforeIds = a.levels.map(l => l.id)
  const afterIds = b.levels.map(l => l.id)
  for (const level of b.levels) {
    const old = a.levels.find(l => l.id === level.id)
    if (!old) changes.push({ kind: 'level', text: tr('escalations.diff.addedLevel', { level: afterIds.indexOf(level.id) + 1, name: level.name }) })
    else if (old.name !== level.name) changes.push({ kind: 'level', text: tr('escalations.diff.renamedLevel', { level: afterIds.indexOf(level.id) + 1, from: old.name, to: level.name }) })
  }
  for (const level of a.levels.filter(l => !afterIds.includes(l.id))) {
    changes.push({ kind: 'level', text: tr('escalations.diff.removedLevel', { level: beforeIds.indexOf(level.id) + 1, name: level.name }) })
  }
  const kept = afterIds.filter(id => beforeIds.includes(id))
  const keptBefore = beforeIds.filter(id => afterIds.includes(id))
  if (kept.join() !== keptBefore.join()) changes.push({ kind: 'level', text: tr('escalations.diff.reordered', { levels: b.levels.map(l => l.name).join(' → ') }) })
  if (a.suspendWhilePending !== b.suspendWhilePending) {
    changes.push({ kind: 'setting', text: b.suspendWhilePending ? tr('escalations.diff.pendingNoLonger') : tr('escalations.diff.pendingToo') })
  }
  for (const key of ROW_KEYS) {
    const ra = a.rows.find(r => r.key === key)!
    const rb = b.rows.find(r => r.key === key)!
    if (ra.enabled !== rb.enabled) changes.push({ kind: 'row', text: tr(rb.enabled ? 'escalations.diff.rowEnabled' : 'escalations.diff.rowDisabled', { row: rowLabel(key) }) })
    b.levels.forEach((level, i) => {
      if (!beforeIds.includes(level.id)) return
      const from = describeCell(ra.cells.find(c => c.levelId === level.id))
      const to = describeCell(rb.cells.find(c => c.levelId === level.id))
      if (from !== to) changes.push({ kind: 'cell', text: tr('escalations.diff.cell', { row: rowLabel(key), level: i + 1, from, to }) })
    })
  }
  return changes
}

// ─── Display helpers ───────────────────────────────────────────────────────────

/** Short badge text for a ticket's level: "L2", or "" when not escalated. */
export function levelBadge(level: number | null | undefined, isEscalated: boolean | null | undefined): string {
  if (!isEscalated) return ''
  return level && level > 0 ? `L${level}` : 'Esc'
}

/**
 * "Acknowledged by Anna Kovács, 5 min ago" for an acknowledged escalation; `''` without an acknowledgement. The time
 * is relative to `now` (the panel's clock), "just now" under a minute.
 */
export function acknowledgementText(by: string | null | undefined, at: string | null | undefined, now: number = Date.now()): string {
  if (!at) return ''
  const minutes = (now - new Date(at).getTime()) / 60_000
  const ago = !Number.isFinite(minutes)
    ? ''
    : minutes < 1 ? tr('tickets.escalation.ack.justNow') : tr('tickets.escalation.ack.durationAgo', { duration: formatMinutes(minutes) })
  const who = by?.trim() ? tr('tickets.escalation.ack.by', { name: by.trim() }) : tr('tickets.escalation.ack.text')
  return ago ? `${who}, ${ago}` : who
}

export const SOURCE_LABELS: Record<string, string> = {
  Matrix: 'Automatic (matrix)',
  Manual: 'Manual',
  Rule: 'Automatic rule',
  Lua: 'Lua script'
}

export function isAutomaticSource(source: string | null | undefined): boolean {
  return !!source && source !== 'Manual'
}

/**
 * Marker classes per level: one hue (orange), lighter to darker as the level rises (an ordinal scale). Always
 * shown together with the "L2" text, so the level never depends on color alone. Light and dark variants.
 */
const LEVEL_TONES = [
  'bg-orange-100 text-orange-950 border-orange-300 dark:bg-orange-950/60 dark:text-orange-100 dark:border-orange-800',
  'bg-orange-200 text-orange-950 border-orange-400 dark:bg-orange-900/70 dark:text-orange-50 dark:border-orange-700',
  'bg-orange-400 text-orange-950 border-orange-500 dark:bg-orange-700 dark:text-white dark:border-orange-500',
  'bg-orange-600 text-white border-orange-700 dark:bg-orange-500 dark:text-orange-950 dark:border-orange-300',
  'bg-orange-800 text-white border-orange-900 dark:bg-orange-300 dark:text-orange-950 dark:border-orange-100'
] as const

export function levelTone(level: number): string {
  return LEVEL_TONES[Math.min(LEVEL_TONES.length, Math.max(1, level)) - 1]!
}

/**
 * Hours of a timeline day when it is not a 24-hour day (daylight-saving change), else null. The
 * overview names such days so a low or high count on them is not misread.
 */
export function irregularDayHours(day: { start?: string | null; end?: string | null }): number | null {
  if (!day.start || !day.end) return null
  const ms = Date.parse(day.end) - Date.parse(day.start)
  if (!Number.isFinite(ms) || ms <= 0) return null
  const hours = Math.round(ms / 360000) / 10
  return hours === 24 ? null : hours
}
