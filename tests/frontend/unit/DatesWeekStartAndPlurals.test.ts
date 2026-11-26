import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { readFileSync, readdirSync } from 'node:fs'
import { join, relative, resolve, sep } from 'node:path'
import { formatDayLabel } from '~/utils/dateFormat'
import { countLabel } from '~/utils/plural'
import { formatTerminalTime } from '~/utils/terminalTicketView'

/**
 * UI review r10 (r8 D1, D3/D4 not fixed): one date format (ISO, 24 h) also for day headings, the kiosk and date
 * pickers; weeks start on Monday; counts with the right noun instead of "(s)".
 */
const APP = resolve(__dirname, '../../../src/frontend/web/app')

describe('day labels and kiosk times', () => {
  it('a day is "Thu 2026-11-26", from the date part for a calendar date', () => {
    expect(formatDayLabel('2026-11-26')).toBe('Thu 2026-11-26')
    expect(formatDayLabel('2026-11-23')).toBe('Mon 2026-11-23')
    expect(formatDayLabel(new Date(2026, 10, 20, 9, 0))).toBe('Fri 2026-11-20')
    expect(formatDayLabel(null)).toBe('—')
  })

  it('the kiosk uses the app format, not "26 Nov, 09:15"', () => {
    expect(formatTerminalTime(new Date(2026, 10, 26, 9, 15).toISOString())).toBe('2026-11-26 09:15')
    expect(formatTerminalTime('nope')).toBe('')
  })
})

describe('calendars start on Monday', () => {
  it('the shared Calendar renders Monday as the first weekday column', async () => {
    const { Calendar } = await import('~/components/ui/calendar')
    const wrapper = mount(Calendar as any, { props: { locale: 'en' } })
    const heads = wrapper.findAll('th').map(th => th.text().trim())
    expect(heads[0]).toMatch(/^M/)
    expect(heads.at(-1)).toMatch(/^S/)
  })

  it('the date picker shows the chosen day as ISO', async () => {
    const { default: DatePicker } = await import('~/components/base/DatePicker.vue')
    const wrapper = mount(DatePicker, { props: { modelValue: '2026-12-23', ariaLabel: 'Due date' } })
    const trigger = wrapper.get('button[aria-label="Due date"]')
    expect(trigger.text()).toContain('2026-12-23')
    expect(trigger.text()).not.toContain('Dec')
  })

  it('no page or component uses a native date input (US order in an en-US browser)', () => {
    const offenders: string[] = []
    const walk = (dir: string) => {
      for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = join(dir, entry.name)
        if (entry.isDirectory()) walk(full)
        else if (entry.name.endsWith('.vue') && /type="date"/.test(readFileSync(full, 'utf8'))) offenders.push(relative(APP, full).split(sep).join('/'))
      }
    }
    walk(join(APP, 'pages'))
    walk(join(APP, 'components'))
    expect(offenders).toEqual([])
  })
})

describe('counts', () => {
  it('countLabel picks the noun by number', () => {
    expect(countLabel(1, 'ticket')).toBe('1 ticket')
    expect(countLabel(0, 'ticket')).toBe('0 tickets')
    expect(countLabel(3, 'entry', 'entries')).toBe('3 entries')
  })

  const NOUN_S = /\b(ticket|item|unit|certificate|image|failure|definition|field|bundle|group|machine|station|task|user|entry|record|part|script|rule)\(s\)/i
  it('no "(s)" plural is left in a visible text of the app or the demo Lua banner', () => {
    const offenders: string[] = []
    const walk = (dir: string) => {
      for (const entry of readdirSync(dir, { withFileTypes: true })) {
        const full = join(dir, entry.name)
        if (entry.isDirectory()) walk(full)
        else if (/\.(vue|ts)$/.test(entry.name)) {
          const lines = readFileSync(full, 'utf8').split('\n')
          // A countable noun followed by "(s)" (code such as `label(s)` is not a noun of this list).
          lines.forEach((line, i) => {
            if (/^\s*(\/\/|\*|\/\*\*)/.test(line)) return
            if (NOUN_S.test(line)) offenders.push(`${relative(APP, full)}:${i + 1}`)
          })
        }
      }
    }
    walk(join(APP, 'pages'))
    walk(join(APP, 'components'))
    expect(offenders).toEqual([])
    const lua = readFileSync(resolve(__dirname, '../../../seed_data/demo/lua/laser_fleet_ui_extensions.lua'), 'utf8')
    expect(lua).not.toContain('ticket(s)')
  })
})
