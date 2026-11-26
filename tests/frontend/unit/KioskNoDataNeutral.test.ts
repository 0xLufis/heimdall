import { describe, it, expect } from 'vitest'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { terminalNoDataReason, terminalValueClass, parseTerminalTelemetry } from '~/utils/terminalTelemetry'

/** UI review r10, B1 kiosk: "No data" tiles were amber next to "LINK OK" (read as a warning) and said nothing why. */
describe('kiosk tiles without a value', () => {
  it('are neutral grey; a reading keeps its colour', () => {
    expect(terminalValueClass(null, 'text-orange-400')).toBe('text-slate-500')
    expect(terminalValueClass(0, 'text-orange-400')).toBe('text-orange-400')
  })
  it('say why when nothing was reported, naming the controller', () => {
    expect(terminalNoDataReason(null, 'nv-ipc-l1-main')).toBe('No PLC values received from nv-ipc-l1-main yet.')
    const some = parseTerminalTelemetry({ state: 'RUNNING', cycleTimeMs: 1200 })
    expect(terminalNoDataReason(some, 'nv-ipc-l1-main')).toBeNull()
  })
  it('the page colours every value tile through terminalValueClass', () => {
    const page = readFileSync(resolve(__dirname, '../../../src/frontend/web/app/pages/terminal/machine/[id].vue'), 'utf8')
    expect(page).not.toMatch(/font-mono text-(orange|yellow)-400 mt-2" data-testid/)
    expect(page.match(/terminalValueClass\(liveTelemetry\./g)?.length).toBe(8)
    expect(page).toContain('data-testid="terminal-no-data-reason"')
  })
})
