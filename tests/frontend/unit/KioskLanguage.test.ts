import fs from 'node:fs'
import path from 'node:path'
import { afterEach, describe, expect, it } from 'vitest'
import { mount } from '@vue/test-utils'
import LanguageSwitcher from '~/components/common/LanguageSwitcher.vue'
import { useAppI18n } from '~/composables/useAppI18n'
import { describeTerminalLoadError } from '~/utils/terminalAccess'
import { formatTelemetryValue, terminalNoDataReason, terminalStateDisplay, terminalTelemetryFreshness } from '~/utils/terminalTelemetry'
import { terminalCheckInLabel } from '~/utils/terminalTicketView'

/**
 * The kiosk and the QR phone page are read on the shop floor, often without a signed-in user: each has its own
 * language switch, and their texts (including the ones the terminal utils build) follow it.
 */
const webDir = path.resolve(__dirname, '../../../src/frontend/web/app')
const read = (file: string) => fs.readFileSync(path.join(webDir, file), 'utf8')

afterEach(() => useAppI18n().setLocale('en'))

describe('kiosk language switch', () => {
  it('the station terminal has it in both layouts and the QR phone page in its header', () => {
    expect(read('pages/terminal/machine/[id].vue').match(/<LanguageSwitcher variant="kiosk" \/>/g)).toHaveLength(2)
    expect(read('pages/mobile/action.vue')).toContain('<LanguageSwitcher variant="kiosk" />')
  })

  it('one touch button switches to the other language and names both', async () => {
    const wrapper = mount(LanguageSwitcher, { props: { variant: 'kiosk' } })
    const button = wrapper.get('[data-testid="language-switcher-kiosk"]')
    expect(button.text()).toContain('EN')
    expect(button.text()).toContain('HU')
    expect(button.attributes('aria-label')).toBe('Language: English. Switch to Magyar')
    await button.trigger('click')
    expect(useAppI18n().locale.value).toBe('hu')
    expect(button.attributes('aria-label')).toBe('Nyelv: Magyar. Váltás erre: English')
    await button.trigger('click')
    expect(useAppI18n().locale.value).toBe('en')
  })
})

describe('kiosk texts built by the terminal utils follow the language', () => {
  it('in Hungarian', () => {
    useAppI18n().setLocale('hu')
    expect(describeTerminalLoadError({ status: 401 }, 'L01').message).toBe('Érvénytelen állomástoken, vagy a terminál nincs hitelesítve.')
    expect(describeTerminalLoadError({ status: 403 }, 'L01-OP010').message).toBe('Ez a munkaállomás nincs hozzárendelve ehhez az állomáshoz: L01-OP010.')
    expect(terminalStateDisplay('RUNNING').label).toBe('ÜZEMEL')
    expect(terminalStateDisplay(null).label).toBe('Nincs adat')
    expect(formatTelemetryValue(null)).toBe('Nincs adat')
    // Hungarian groups from five digits on (CLDR): 1234,5 but 12 345,6.
    expect(formatTelemetryValue(1234.5, 1)).toBe('1234,5')
    expect(formatTelemetryValue(12345.6, 1)).toMatch(/^12\s345,6$/)
    expect(terminalTelemetryFreshness({ state: 'STALE', lastDataAt: null } as never).text).toBe('Az utolsó érték ideje ismeretlen')
    expect(terminalNoDataReason(null, 'IPC-01')).toBe('Még nem érkezett PLC-érték innen: IPC-01.')
    expect(terminalCheckInLabel(null)).toBe('Még nem jelentkezett be')
  })

  it('in English (the default, which the BFF also gets)', () => {
    expect(describeTerminalLoadError({ status: 401 }, 'L01').message).toBe('Station token invalid or unauthenticated.')
    expect(terminalStateDisplay('RUNNING').label).toBe('RUNNING')
    expect(formatTelemetryValue(1234.5, 1)).toBe('1,234.5')
    expect(terminalCheckInLabel(null)).toBe('Not checked in')
  })
})
