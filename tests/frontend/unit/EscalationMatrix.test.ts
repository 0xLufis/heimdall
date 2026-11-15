import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { createSSRApp, h, ref, type Component } from 'vue'
import { renderToString } from 'vue/server-renderer'

vi.mock('vue-router', () => ({
  useRoute: () => ({ params: {}, query: {}, path: '/dashboard/escalations' }),
  useRouter: () => ({ push: vi.fn(), replace: vi.fn() }),
  onBeforeRouteLeave: vi.fn()
}))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn(), warning: vi.fn() }) }))

import {
  addLevel, cellIssues, countdown, diffMatrices, formatMinutes, LADDER_LABEL_CLEARANCE_PCT, ladderScale, levelBadge, matricesEqual, moveLevel,
  normalizeMatrix, parseDuration, removeLevel, renameLevel, rowThresholds, setRowEnabled, targetLabel, updateCell, validateMatrix,
  type EscalationMatrix, type TicketEscalationState
} from '~/utils/escalationMatrix'
import { isEscalationRoute } from '~~/server/utils/escalationProxy'
import EscalationLadder from '~/components/escalations/EscalationLadder.vue'
import EscalationMatrixGrid from '~/components/escalations/EscalationMatrixGrid.vue'
import TicketEscalationPanel from '~/components/escalations/TicketEscalationPanel.vue'

/** The backend's built-in default (EscalationMatrixDefaults). */
function defaultMatrix(): EscalationMatrix {
  const levels = [
    { id: 'l1', name: 'Shift lead' },
    { id: 'l2', name: 'Responsible engineer' },
    { id: 'l3', name: 'Maintenance manager' },
    { id: 'l4', name: 'Plant management' }
  ]
  const targets = [
    { target: { kind: 'Role', value: 'shift_leader', label: 'Shift leader' }, handover: 'Notification' },
    { target: { kind: 'DedicatedEngineer' }, handover: 'HandOff' },
    { target: { kind: 'Role', value: 'manager', label: 'Manager' }, handover: 'ParallelWork' },
    { target: { kind: 'Role', value: 'plant_director', label: 'Plant director' }, handover: 'Notification' }
  ]
  const row = (key: string, cells: [number, boolean][]) => ({
    key, enabled: true,
    cells: cells.map(([m, enabled], i) => ({ levelId: levels[i]!.id, enabled, thresholdMinutes: m, ...targets[i]! }))
  })
  return {
    levels,
    suspendWhilePending: true,
    rows: [
      row('LineStop', [[5, true], [15, true], [30, true], [60, true]]),
      row('Critical', [[15, true], [30, true], [60, true], [120, true]]),
      row('High', [[30, true], [120, true], [240, true], [480, false]]),
      row('Medium', [[120, true], [480, true], [1440, true], [2880, false]]),
      row('Low', [[480, true], [1440, true], [2880, false], [4320, false]])
    ]
  }
}

describe('escalation matrix utils', () => {
  it('accepts the default matrix and refuses thresholds that do not increase along a row', () => {
    expect(validateMatrix(defaultMatrix()).errors).toEqual([])
    const broken = updateCell(defaultMatrix(), 'Critical', 'l3', { thresholdMinutes: 30 })
    const { errors } = validateMatrix(broken)
    expect(errors).toHaveLength(1)
    expect(errors[0]!.path).toBe('rows.Critical.cells.l3.thresholdMinutes')
    expect(cellIssues(validateMatrix(broken), 'Critical', 'l3').errors).toHaveLength(1)
    // A disabled cell is skipped.
    expect(validateMatrix(updateCell(broken, 'Critical', 'l3', { enabled: false })).errors).toEqual([])
  })

  it('checks names, targets and handover like the backend', () => {
    let m = renameLevel(defaultMatrix(), 'l2', 'SHIFT LEAD')
    m = updateCell(m, 'High', 'l1', { target: { kind: 'Role', value: 'wizard' } })
    m = updateCell(m, 'High', 'l2', { target: { kind: 'PersonnelGroup', value: '' } })
    m = updateCell(m, 'High', 'l3', { handover: 'Shout' })
    const paths = validateMatrix(m).errors.map(e => e.path)
    expect(paths).toEqual(expect.arrayContaining([
      'levels[1].name', 'rows.High.cells.l1.target.value', 'rows.High.cells.l2.target.value', 'rows.High.cells.l3.handover'
    ]))
    const slowLineStop = updateCell(defaultMatrix(), 'LineStop', 'l2', { thresholdMinutes: 40 })
    const lineStopFixed = updateCell(updateCell(slowLineStop, 'LineStop', 'l3', { thresholdMinutes: 45 }), 'LineStop', 'l4', { thresholdMinutes: 60 })
    expect(validateMatrix(lineStopFixed).warnings.map(w => w.path)).toContain('rows.LineStop.cells.l2.thresholdMinutes')
  })

  it('adds, moves, renames and removes levels (max 5, min 1)', () => {
    let m = addLevel(defaultMatrix(), 'OEM')!
    expect(m.levels.map(l => l.id)).toEqual(['l1', 'l2', 'l3', 'l4', 'l5'])
    expect(m.rows.every(r => r.cells.length === 5 && r.cells[4]!.enabled === false)).toBe(true)
    expect(addLevel(m)).toBeNull()
    m = moveLevel(m, 'l5', -1)
    expect(m.levels.map(l => l.id)).toEqual(['l1', 'l2', 'l3', 'l5', 'l4'])
    expect(m.rows[0]!.cells.map(c => c.levelId)).toEqual(['l1', 'l2', 'l3', 'l5', 'l4'])
    m = removeLevel(m, 'l5')!
    expect(m.levels).toHaveLength(4)
    let one = defaultMatrix()
    for (const id of ['l2', 'l3', 'l4']) one = removeLevel(one, id)!
    expect(removeLevel(one, 'l1')).toBeNull()
  })

  it('parses and formats durations', () => {
    expect(parseDuration('90')).toBe(90)
    expect(parseDuration('1.5h')).toBe(90)
    expect(parseDuration('2h 30m')).toBe(150)
    expect(parseDuration('1d 4h')).toBe(1680)
    expect(parseDuration('soon')).toBeNull()
    expect(parseDuration('2h banana')).toBeNull()
    expect(formatMinutes(45)).toBe('45 min')
    expect(formatMinutes(150)).toBe('2 h 30 min')
    expect(formatMinutes(2880)).toBe('2 d')
  })

  it('scales a ladder linearly with round ticks and room after the last level', () => {
    const scale = ladderScale(rowThresholds(defaultMatrix(), 'Critical'))
    expect(scale.end).toBeGreaterThanOrEqual(120 * 1.12)
    expect(scale.steps.map(s => s.percent)).toEqual([15, 30, 60, 120].map(m => Math.round(m / scale.end * 10000) / 100))
    expect(scale.ticks[0]!.label).toBe('0')
    expect(scale.ticks.length).toBeGreaterThanOrEqual(3)
    expect(scale.ticks.length).toBeLessThanOrEqual(7)
    expect(scale.ticks.at(-1)!.percent).toBe(100)
    expect(rowThresholds(setRowEnabled(defaultMatrix(), 'Low', false), 'Low')).toEqual([])
    expect(rowThresholds(defaultMatrix(), 'High').map(t => t.level)).toEqual([1, 2, 3])
  })

  it('leaves out tick labels that would print over a level marker\'s own time', () => {
    // Line stop: 5 / 15 / 30 / 60 min -> ticks every 15 min; 15, 30 and 60 coincide with markers.
    const scale = ladderScale(rowThresholds(defaultMatrix(), 'LineStop'))
    for (const tick of scale.ticks) {
      const clash = scale.steps.some(s => Math.abs(s.percent - tick.percent) < LADDER_LABEL_CLEARANCE_PCT)
      if (tick.minutes > 0 && clash) expect(tick.label).toBe('')
    }
    expect(scale.ticks[0]!.label).toBe('0')
    expect(scale.ticks.some(t => t.minutes > 0 && t.label !== '')).toBe(true)
  })

  it('describes the differences between two versions', () => {
    const before = defaultMatrix()
    let after = renameLevel(before, 'l1', 'Line lead')
    after = updateCell(after, 'High', 'l2', { thresholdMinutes: 90 })
    after = setRowEnabled(after, 'Low', false)
    after = { ...after, suspendWhilePending: false }
    const text = diffMatrices(before, after).map(c => c.text)
    expect(text).toContain('Renamed L1 "Shift lead" → "Line lead"')
    expect(text.some(t => t.startsWith('High L2: 2 h →') && t.includes('⇒ 1 h 30 min'))).toBe(true)
    expect(text).toContain('Low row disabled')
    expect(text).toContain('Pending tickets escalate too')
    expect(diffMatrices(before, defaultMatrix())).toEqual([])
    expect(matricesEqual(before, normalizeMatrix(defaultMatrix()))).toBe(true)
    expect(matricesEqual(before, after)).toBe(false)
  })

  it('formats countdowns, labels and badges', () => {
    const now = Date.parse('2026-11-15T10:00:00Z')
    expect(countdown('2026-11-15T10:12:00Z', now)).toMatchObject({ text: 'in 12 min', overdue: false })
    expect(countdown('2026-11-15T09:57:00Z', now)).toMatchObject({ text: 'overdue 3 min', overdue: true })
    expect(targetLabel({ kind: 'External', value: 'OEM hotline' })).toBe('OEM hotline')
    expect(targetLabel({ kind: 'Role', value: 'plant_director' })).toBe('Plant Director')
    expect(levelBadge(2, true)).toBe('L2')
    expect(levelBadge(0, true)).toBe('Esc')
    expect(levelBadge(3, false)).toBe('')
  })
})

describe('escalation BFF routes', () => {
  it('forwards only the known escalation routes', () => {
    const id = '0b2f4c4e-62a1-4a63-9b1e-0b7c6c1f9a01'
    expect(isEscalationRoute('GET', 'matrix')).toBe(true)
    expect(isEscalationRoute('PUT', 'matrix')).toBe(true)
    expect(isEscalationRoute('POST', 'matrix/versions/3/restore')).toBe(true)
    expect(isEscalationRoute('POST', `tickets/${id}/escalate`)).toBe(true)
    expect(isEscalationRoute('GET', `tickets/${id}`)).toBe(true)
    expect(isEscalationRoute('DELETE', 'matrix')).toBe(false)
    expect(isEscalationRoute('PUT', 'overview')).toBe(false)
    expect(isEscalationRoute('GET', '../users')).toBe(false)
    expect(isEscalationRoute('POST', 'tickets/not-a-guid/escalate')).toBe(false)
  })
})

describe('escalation components', () => {
  it('EscalationLadder places one marker per level and the "now" marker in ticket mode', () => {
    const steps = rowThresholds(defaultMatrix(), 'Critical').map(t => ({ ...t, name: `Level ${t.level}`, reached: t.level <= 2, current: t.level === 2 }))
    const now = Date.parse('2026-11-15T10:00:00Z')
    const wrapper = mount(EscalationLadder, { props: { steps, createdAt: '2026-11-15T09:20:00Z', now } })
    expect(wrapper.findAll('[data-level]')).toHaveLength(4)
    expect(wrapper.find('[data-testid="ladder-now"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Escalation ladder: L1 Level 1 after 15 min (reached); L2 Level 2 after 30 min (current)')
    expect(mount(EscalationLadder, { props: { steps: [] } }).text()).toContain('no level is enabled')
  })

  it('EscalationMatrixGrid shows each cell and emits edits', async () => {
    const matrix = defaultMatrix()
    const wrapper = mount(EscalationMatrixGrid, { props: { matrix, validation: validateMatrix(matrix), directory: null } })
    const cell = wrapper.find('[data-cell="Critical:l2"]')
    expect(cell.text()).toContain('30 min')
    expect(cell.text()).toContain('Responsible engineer')
    expect(cell.text()).toContain('Hand off')
    expect(wrapper.find('[data-cell="High:l4"]').text()).toContain('off')

    const names = wrapper.findAll('[data-testid="level-name"]')
    await names[0]!.setValue('Line lead')
    await names[0]!.trigger('change')
    const emitted = wrapper.emitted('update:matrix')!.at(-1)![0] as EscalationMatrix
    expect(emitted.levels[0]!.name).toBe('Line lead')

    await wrapper.findAll('[data-testid="remove-level"]')[3]!.trigger('click')
    expect((wrapper.emitted('update:matrix')!.at(-1)![0] as EscalationMatrix).levels).toHaveLength(3)
  })

  it('EscalationMatrixGrid marks invalid cells', () => {
    const matrix = updateCell(defaultMatrix(), 'Low', 'l2', { thresholdMinutes: 60 })
    const wrapper = mount(EscalationMatrixGrid, { props: { matrix, validation: validateMatrix(matrix), directory: null } })
    expect(wrapper.find('[data-cell="Low:l2"]').attributes('aria-label')).toContain('has errors')
  })
})

function ticketState(overrides: Partial<TicketEscalationState> = {}): TicketEscalationState {
  const created = new Date(Date.now() - 40 * 60_000).toISOString()
  const at = (m: number) => new Date(Date.parse(created) + m * 60_000).toISOString()
  return {
    ticketId: 't-1', ticketNumber: 'TKT-000042', title: 'Gripper timeout', status: 'InProgress', priority: 'Critical', isLineStop: false,
    stationName: 'OP090', createdAt: created, isEscalated: true, level: 2, levelName: 'Responsible engineer', levelReachedAt: at(30),
    target: 'Responsible engineer: Anna Kovács', handover: 'HandOff', source: 'Matrix', rowKey: 'Critical', resolved: false, suspended: false,
    nextLevel: 3, nextLevelName: 'Maintenance manager', nextDueAt: at(60), nextTarget: 'Manager', matrixVersion: 1, reason: 'Matrix: Critical L2 after 30 min',
    ladder: [15, 30, 60, 120].map((m, i) => ({
      level: i + 1, levelId: `l${i + 1}`, name: ['Shift lead', 'Responsible engineer', 'Maintenance manager', 'Plant management'][i]!, enabled: true,
      thresholdMinutes: m, dueAt: at(m), due: m <= 40, reached: i < 2, reachedAt: i === 1 ? at(30) : null, current: i === 1,
      targetKind: 'Role', targetLabel: ['Shift leader', 'Responsible engineer: Anna Kovács', 'Manager', 'Plant director'][i]!, handover: 'Notification',
      recipients: i === 2 ? [{ id: 'u-m', name: 'Marta Manager' }] : []
    })),
    history: [{ id: 'e1', action: 'Escalated', source: 'Matrix', level: 2, levelName: 'Responsible engineer', recipients: [], handover: 'HandOff', occurredAt: at(30), actor: 'System:EscalationMatrix' }],
    ...overrides
  }
}

const stubs = { NuxtLink: { props: ['to'], template: '<a :href="to"><slot /></a>' } }

describe('TicketEscalationPanel', () => {
  beforeEach(() => {
    vi.stubGlobal('$fetch', vi.fn(async () => ticketState()))
  })

  it('shows the current level, the countdown to the next level, the ladder and the resolved people', async () => {
    const wrapper = mount(TicketEscalationPanel, { props: { ticketId: 't-1' }, global: { stubs } })
    await flushPromises()
    expect(wrapper.find('[data-testid="escalation-current"]').text()).toContain('L2')
    expect(wrapper.find('[data-testid="escalation-next"]').text()).toMatch(/L3 Maintenance manager in (19|20) min → Manager/)
    expect(wrapper.find('[data-step="2"]').text()).toContain('current')
    expect(wrapper.find('[data-step="3"]').text()).toContain('Marta Manager')
    expect(wrapper.find('[data-testid="ladder-now"]').exists()).toBe(true)
    expect(wrapper.find('[data-testid="deescalate"]').exists()).toBe(true)
    wrapper.unmount()
  })

  it('says when the escalation is held while Pending', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => ticketState({ suspended: true, status: 'Pending' })))
    const wrapper = mount(TicketEscalationPanel, { props: { ticketId: 't-1' }, global: { stubs } })
    await flushPromises()
    expect(wrapper.text()).toContain('held while Pending')
    expect(wrapper.find('[data-testid="escalation-next"]').exists()).toBe(false)
    wrapper.unmount()
  })
})

// ─── Pages: skeleton first, then content ─────────────────────────────────────

const nuxtStates = new Map<string, unknown>()
let release: () => void = () => {}

function stubPageGlobals(respond: (url: string) => unknown) {
  const gate = new Promise<void>(resolve => { release = resolve })
  vi.stubGlobal('definePageMeta', () => {})
  vi.stubGlobal('useState', (key: string, init?: () => unknown) => {
    if (!nuxtStates.has(key)) nuxtStates.set(key, ref(init ? init() : undefined))
    return nuxtStates.get(key)
  })
  vi.stubGlobal('$fetch', vi.fn(async (url: string) => { await gate; return respond(url) }))
}

async function serverHtml(component: Component): Promise<string> {
  const app = createSSRApp({ render: () => h(component) })
  app.component('NuxtLink', stubs.NuxtLink)
  app.config.warnHandler = () => {}
  return renderToString(app)
}

const matrixResponse = { matrix: { organizationKey: 'org-a', version: 3, inherited: false, ownVersion: 3, updatedAt: '2026-11-15T08:00:00Z', updatedBy: 'Marta', changeNote: 'OEM contract', definition: defaultMatrix(), runnerLastRunAt: null }, canEdit: true, validation: { errors: [], warnings: [] } }

describe('escalation pages', { timeout: 30000 }, () => {
  it('/dashboard/escalations/matrix: skeleton on the server and on mount, then the editable grid', async () => {
    stubPageGlobals(url => url.includes('/directory') ? { groups: [], users: [], roles: [] } : url.includes('/preview') ? ticketState() : matrixResponse)
    const Page = (await import('~/pages/dashboard/escalations/matrix.vue')).default
    const html = await serverHtml(Page)
    expect(html).toContain('data-skeleton-part')
    expect(html).not.toContain('data-testid="escalation-matrix-grid"')

    const wrapper = mount(Page, { global: { stubs } })
    expect(wrapper.find('[data-testid="escalation-matrix-grid"]').exists()).toBe(false)
    release()
    await flushPromises()
    expect(wrapper.find('[data-testid="escalation-matrix-grid"]').exists()).toBe(true)
    expect(wrapper.text()).toContain('Version 3')
    expect(wrapper.find('[data-testid="save-matrix"]').attributes('disabled')).toBeDefined() // nothing changed yet

    const names = wrapper.findAll('[data-testid="level-name"]')
    await names[0]!.setValue('Line lead')
    await names[0]!.trigger('change')
    expect(wrapper.text()).toContain('Unsaved changes')
    expect(wrapper.find('[data-testid="save-matrix"]').attributes('disabled')).toBeUndefined()
    wrapper.unmount()
  })

  it('/dashboard/escalations: skeleton first, then lanes per level with countdowns and the per-day table', async () => {
    const overview = {
      generatedAt: new Date().toISOString(), days: 7, matrixVersion: 3, runnerLastRunAt: new Date().toISOString(),
      levels: [{ level: 1, name: 'Shift lead', active: 0 }, { level: 2, name: 'Responsible engineer', active: 1 }, { level: 3, name: 'Maintenance manager', active: 0 }, { level: 4, name: 'Plant management', active: 0 }],
      active: [ticketState()],
      kpis: { activeTotal: 1, activeAutomatic: 1, activeManual: 0, nextLevelWithinHour: 1, reachedInWindow: 5, closedInWindow: 4, meanMinutesToDeescalate: 42 },
      timeline: Array.from({ length: 7 }, (_, i) => ({ date: `2026-11-${String(9 + i).padStart(2, '0')}`, perLevel: [i, 1, 0, 0], automatic: i, manual: 1 }))
    }
    stubPageGlobals(() => overview)
    const Page = (await import('~/pages/dashboard/escalations/index.vue')).default
    const html = await serverHtml(Page)
    expect(html).toContain('data-skeleton-part="stat-tiles"')

    const wrapper = mount(Page, { global: { stubs } })
    release()
    await flushPromises()
    expect(wrapper.find('[data-skeleton-part="stat-tiles"]').exists()).toBe(false)
    expect(wrapper.find('[data-kpi="mttd"]').text()).toContain('42 min')
    const lane = wrapper.find('[data-lane="2"]')
    expect(lane.text()).toContain('Gripper timeout')
    expect(lane.text()).toContain('Responsible engineer: Anna Kovács')
    expect(lane.find('[data-testid="next-level"]').text()).toMatch(/L3 in (19|20) min/)
    expect(wrapper.find('[data-lane="1"]').text()).toContain('No ticket at this level')
    expect(wrapper.findAll('[data-testid="escalation-heat"] tbody tr')).toHaveLength(7)
    wrapper.unmount()
  })
})
