import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import type { LuaSchedule, LuaScriptRun } from '@/types/lua'

// The hub: tests push LuaScriptRunFinished events through `hubHandler`.
let hubHandler: ((event: any) => void) | null = null
vi.mock('~/services/maintenance', () => ({
  getMaintenanceService: () => ({
    subscribeToEvents: (handler: (event: any) => void) => {
      hubHandler = handler
      return () => { hubHandler = null }
    }
  })
}))

import {
  buildCron,
  cronError,
  describeCron,
  describeInterval,
  presetFromCron,
  DEFAULT_PRESET,
  formatInZone
} from '@/utils/lua/cronSchedule'
import LuaScheduleEditor from '@/components/lua/LuaScheduleEditor.vue'
import LuaRunHistory from '@/components/lua/LuaRunHistory.vue'
import LuaScheduleOverview from '@/components/lua/LuaScheduleOverview.vue'
import { pickChoice } from './helpers/choiceControls'

describe('cron presets and descriptions', () => {
  it('builds 5-field expressions from presets and reads them back', () => {
    const cases: Array<[Partial<typeof DEFAULT_PRESET>, string]> = [
      [{ kind: 'minutes', everyMinutes: 5 }, '*/5 * * * *'],
      [{ kind: 'minutes', everyMinutes: 1 }, '* * * * *'],
      [{ kind: 'hourly', minute: 15 }, '15 * * * *'],
      [{ kind: 'daily', hour: 6, minute: 30 }, '30 6 * * *'],
      [{ kind: 'weekly', hour: 7, minute: 0, weekdays: [5, 1, 3] }, '0 7 * * 1,3,5'],
      [{ kind: 'monthly', hour: 2, minute: 0, dayOfMonth: 15 }, '0 2 15 * *']
    ]
    for (const [preset, expression] of cases) {
      const built = buildCron({ ...DEFAULT_PRESET, ...preset })
      expect(built).toBe(expression)
      const back = presetFromCron(built)
      expect(back.kind).toBe(preset.kind)
      expect(buildCron(back)).toBe(expression)
    }
    expect(presetFromCron('0 0 1 1 *').kind).toBe('custom')
    expect(presetFromCron('@daily').kind).toBe('daily')
  })

  it('describes expressions in words', () => {
    expect(describeCron('*/5 * * * *')).toBe('Every 5 minutes')
    expect(describeCron('0 * * * *')).toBe('Every hour, on the hour')
    expect(describeCron('15 * * * *')).toBe('Every hour at 15 minutes past')
    expect(describeCron('30 6 * * *')).toBe('At 06:30 every day')
    expect(describeCron('0 7 * * 1-5')).toBe('At 07:00 on weekdays')
    expect(describeCron('0 7 * * 1,3')).toBe('At 07:00 on Monday and Wednesday')
    expect(describeCron('0 2 15 * *')).toBe('At 02:00 on day 15 of the month')
    expect(describeCron('0 8,17 * * *')).toBe('At 08:00 and 17:00 every day')
    expect(describeCron('0 0 1 JAN *')).toBe('At 00:00 on day 1 of the month in January')
    expect(describeCron('0 */2 * * *')).toBe('Every 2 hours at 00 minutes past')
    expect(describeCron('@hourly')).toBe('Every hour, on the hour')
    expect(describeCron('not cron')).toBeNull()
  })

  it('checks expressions locally', () => {
    expect(cronError('*/5 * * * *')).toBeNull()
    expect(cronError('* * * * * *')).toMatch(/5 fields/)
    expect(cronError('61 * * * *')).toMatch(/minute must be between 0 and 59/)
    expect(cronError('0 25 * * *')).toMatch(/hour/)
    expect(cronError('*/0 * * * *')).toMatch(/step/)
    expect(cronError('')).toMatch(/required/)
    expect(cronError('@sometimes')).toMatch(/Unknown macro/)
  })

  it('describes intervals and formats instants in the schedule zone', () => {
    expect(describeInterval(900)).toBe('Every 15 minutes')
    expect(describeInterval(3600)).toBe('Every hour')
    expect(describeInterval(7200)).toBe('Every 2 hours')
    expect(describeInterval(86400 * 2)).toBe('Every 2 days')
    expect(formatInZone('2026-11-16T14:00:00Z', 'America/New_York')).toMatch(/09:00/)
    expect(formatInZone('2026-11-16T14:00:00Z', 'Asia/Tokyo')).toMatch(/23:00/)
  })
})

const schedule = (overrides: Partial<LuaSchedule> = {}): LuaSchedule => ({
  scriptId: 's1',
  scriptName: 'Nightly report',
  scriptScheduled: true,
  scriptActive: true,
  configured: true,
  kind: 'Cron',
  cronExpression: '30 6 * * *',
  intervalSeconds: null,
  timeZone: 'Europe/Berlin',
  startsAt: null,
  endsAt: null,
  enabled: true,
  missedRunPolicy: 'Skip',
  timeoutSeconds: 30,
  maxTimeoutSeconds: 300,
  targetStationIds: [],
  targetMachineGroupIds: [],
  nextRunAt: '2026-11-15T05:30:00Z',
  lastRunAt: null,
  lastRunStatus: null,
  running: false,
  ...overrides
})

const run = (overrides: Partial<LuaScriptRun> = {}): LuaScriptRun => ({
  id: 'r1',
  scriptId: 's1',
  trigger: 'Schedule',
  scheduledFor: '2026-11-14T05:30:00Z',
  startedAt: '2026-11-14T05:30:01Z',
  finishedAt: '2026-11-14T05:30:02Z',
  status: 'Succeeded',
  durationMs: 840,
  output: 'all good',
  error: null,
  writesApplied: 2,
  ...overrides
})

describe('LuaScheduleEditor', () => {
  let fetchMock: ReturnType<typeof vi.fn>

  beforeEach(() => {
    hubHandler = null
    fetchMock = vi.fn((url: string, opts?: any) => {
      if (url.endsWith('/schedules/preview')) {
        if (opts.body.cronExpression === '0 0 31 2 *') return Promise.reject({ data: { message: 'The schedule never runs again.' } })
        return Promise.resolve({ timeZone: opts.body.timeZone, nextRuns: ['2026-11-15T05:30:00Z', '2026-11-16T05:30:00Z'] })
      }
      if (url.endsWith('/scripts/s1/schedule') && opts?.method === 'PUT') return Promise.resolve(schedule({ ...opts.body }))
      if (url.endsWith('/scripts/s1/schedule')) return Promise.resolve(schedule())
      if (url.endsWith('/schedule/pause')) return Promise.resolve(schedule({ enabled: false }))
      if (url.endsWith('/schedule/run-now')) return Promise.resolve(run({ id: 'r9', trigger: 'RunNow' }))
      return Promise.reject(new Error(`unexpected ${url}`))
    })
    ;(globalThis as any).$fetch = fetchMock
  })
  afterEach(() => vi.unstubAllGlobals())

  const settle = async () => {
    await flushPromises()
    await new Promise(resolve => setTimeout(resolve, 400)) // preview debounce
    await flushPromises()
  }

  it('loads the schedule, describes it and previews the next runs from the backend', async () => {
    const wrapper = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: true } })
    await settle()
    expect(wrapper.get('[data-testid="schedule-description"]').text()).toBe('At 06:30 every day')
    expect(wrapper.get('[data-testid="cron-expression-preview"]').text()).toBe('30 6 * * *')
    expect(wrapper.get('[data-testid="schedule-timezone"]').text()).toBe('Europe/Berlin')
    const preview = fetchMock.mock.calls.find(c => String(c[0]).endsWith('/schedules/preview'))!
    expect(preview[1].body).toMatchObject({ kind: 'Cron', cronExpression: '30 6 * * *', timeZone: 'Europe/Berlin', count: 5 })
    expect(wrapper.get('[data-testid="schedule-next-runs"]').findAll('li')).toHaveLength(2)
    expect(wrapper.get('[data-testid="schedule-state"]').text()).toBe('Active')
  })

  it('shows local cron errors without asking the backend, and backend reasons for the rest', async () => {
    const wrapper = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: true } })
    await settle()
    await wrapper.get('[data-testid="cron-preset"]').setValue('custom')
    await wrapper.get('[data-testid="cron-expression"]').setValue('* * * * * *')
    const before = fetchMock.mock.calls.length
    await settle()
    expect(wrapper.get('[data-testid="schedule-description"]').text()).toMatch(/5 fields/)
    expect(fetchMock.mock.calls.length).toBe(before)
    expect(wrapper.get('[data-testid="schedule-save"]').attributes('disabled')).toBeDefined()

    await wrapper.get('[data-testid="cron-expression"]').setValue('0 0 31 2 *')
    await settle()
    expect(wrapper.get('[data-testid="schedule-preview-error"]').text()).toBe('The schedule never runs again.')
  })

  it('saves presets as cron with zone and policy, pauses and runs now', async () => {
    const wrapper = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: true } })
    await settle()
    await wrapper.get('[data-testid="cron-preset"]').setValue('minutes')
    await pickChoice(wrapper, '[data-testid="schedule-missed-policy"]', 'Run once on catch-up')
    await wrapper.get('[data-testid="schedule-save"]').trigger('click')
    await flushPromises()
    const put = fetchMock.mock.calls.find(c => c[1]?.method === 'PUT')!
    expect(put[0]).toBe('/api/v1/lua/scripts/s1/schedule')
    expect(put[1].body).toMatchObject({ kind: 'Cron', cronExpression: '*/5 * * * *', timeZone: 'Europe/Berlin', missedRunPolicy: 'RunOnce', enabled: true, timeoutSeconds: 30 })

    await wrapper.get('[data-testid="schedule-pause-toggle"]').trigger('click')
    await flushPromises()
    expect(fetchMock.mock.calls.some(c => String(c[0]).endsWith('/schedule/pause'))).toBe(true)
    expect(wrapper.get('[data-testid="schedule-state"]').text()).toBe('Paused')

    await wrapper.get('[data-testid="schedule-run-now"]').trigger('click')
    await flushPromises()
    // Run now asks in the app's dialog (was the browser's confirm()); nothing runs before the answer.
    expect(fetchMock.mock.calls.some(c => String(c[0]).endsWith('/schedule/run-now'))).toBe(false)
    expect(document.body.textContent).toContain('Run this script now, for real?')
    document.querySelector<HTMLButtonElement>('[data-testid="confirm-action"]')!.click()
    await flushPromises()
    expect(wrapper.emitted('ran')?.[0]?.[0]).toMatchObject({ id: 'r9', trigger: 'RunNow' })
  })

  it('is read-only without the authoring role', async () => {
    const wrapper = mount(LuaScheduleEditor, { props: { scriptId: 's1', canEdit: false } })
    await settle()
    expect(wrapper.find('[data-testid="schedule-save"]').exists()).toBe(false)
    expect(wrapper.find('fieldset').attributes('disabled')).toBeDefined()
    expect(wrapper.find('[data-testid="schedule-run-now"]').exists()).toBe(true)
  })
})

describe('LuaRunHistory', () => {
  beforeEach(() => {
    hubHandler = null
    ;(globalThis as any).$fetch = vi.fn(() => Promise.resolve({
      items: [run(), run({ id: 'r2', status: 'TimedOut', error: 'Script execution timed out after exceeding 30.0s limit.', durationMs: 30_400 }), run({ id: 'r3', status: 'Skipped', output: '3 occurrence(s) were missed' })],
      total: 3,
      page: 1,
      pageSize: 10
    }))
  })

  it('lists runs with status chips and details, and adds finished runs live', async () => {
    const wrapper = mount(LuaRunHistory, { props: { scriptId: 's1' } })
    await flushPromises()
    expect(wrapper.findAll('[data-testid="run-status"]').map(s => s.text())).toEqual(['Succeeded', 'Timed out', 'Skipped'])
    expect(wrapper.text()).toContain('30.4 s')

    await wrapper.findAll('[data-testid="run-history-row"] button')[1]!.trigger('click')
    expect(wrapper.get('[data-testid="run-details"]').text()).toContain('timed out')

    // Another script's run is ignored; this script's run is prepended.
    hubHandler!({ type: 'LuaScriptRunFinished', luaRun: run({ id: 'other', scriptId: 's2' }) })
    hubHandler!({ type: 'LuaScriptRunFinished', luaRun: run({ id: 'r4', status: 'Failed', error: 'boom' }) })
    await flushPromises()
    expect(wrapper.findAll('[data-testid="run-status"]').map(s => s.text())).toEqual(['Failed', 'Succeeded', 'Timed out', 'Skipped'])
    expect(wrapper.text()).toContain('(4)')
  })
})

describe('LuaScheduleOverview', () => {
  it('lists scheduled scripts with state and next run, and selects one', async () => {
    ;(globalThis as any).$fetch = vi.fn(() => Promise.resolve([
      schedule(),
      schedule({ scriptId: 's2', scriptName: 'Paused job', enabled: false, kind: 'Interval', intervalSeconds: 900, cronExpression: null }),
      schedule({ scriptId: 's3', scriptName: 'Unsaved', configured: false })
    ]))
    const wrapper = mount(LuaScheduleOverview)
    await flushPromises()
    const rows = wrapper.findAll('[data-testid="schedule-overview-row"]')
    expect(rows).toHaveLength(3)
    expect(rows[0]!.text()).toContain('At 06:30 every day')
    expect(rows[0]!.text()).toContain('Active')
    expect(rows[1]!.text()).toContain('Every 15 minutes')
    expect(rows[1]!.text()).toContain('Paused')
    expect(rows[2]!.text()).toContain('No schedule')
    await rows[1]!.trigger('click')
    expect(wrapper.emitted('select')?.[0]).toEqual(['s2'])
  })
})
