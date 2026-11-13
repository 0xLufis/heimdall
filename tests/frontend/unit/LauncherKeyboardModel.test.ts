import { describe, it, expect, vi } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { nextTick } from 'vue'
import LauncherPanel from '~/components/launcher/LauncherPanel.vue'
import { registerLauncherProvider, useLauncherProviders } from '~/composables/useLauncherProviders'
import { createHelpProvider } from '~/utils/launcher/localProviders'
import type { LauncherEffects } from '~/composables/useLauncherSession'
import type { LauncherMatchContext, LauncherProvider, LauncherResult } from '~/types/launcher'

const row = (providerId: string, id: string, title: string, extra: Partial<LauncherResult> = {}): LauncherResult => ({
  id: `${providerId}:${id}`,
  providerId,
  kind: 'station',
  title,
  icon: 'i-lucide-factory',
  score: 0,
  searchFields: [title],
  frecencyKey: `station:${id}`,
  actions: [
    { id: 'open', label: 'Open', route: `/open/${id}` },
    { id: 'telemetry', label: 'Telemetry', route: `/telemetry/${id}` },
    { id: 'copy-id', label: 'Copy ID', copy: id }
  ],
  ...extra
})

const stations: LauncherProvider = {
  id: 'stations',
  label: 'Stations',
  scope: 'stations',
  weight: 1,
  order: 10,
  match: () => [row('stations', 'op10', 'L01-OP010'), row('stations', 'op20', 'L01-OP020'), row('stations', 'op30', 'L01-OP030')]
}

const tickets: LauncherProvider = {
  id: 'tickets',
  label: 'Tickets',
  scope: 'tickets',
  weight: 1,
  order: 20,
  remote: true,
  match: (q) => Promise.resolve([row('tickets', 't42', 'Gripper fault', { kind: 'ticket', exactKeys: ['TKT-000042'], searchFields: ['Gripper fault', 'TKT-000042'] })].filter(() => q.text.length > 0))
}

const context = (): Omit<LauncherMatchContext, 'scoped'> => ({
  currentRoute: '/dashboard/overview',
  origin: 'https://h',
  isModuleEnabled: () => true,
  frecency: () => 0,
  recent: () => []
})

function setup(providers: LauncherProvider[] = [stations, tickets, createHelpProvider()]) {
  const effects: LauncherEffects & { navigate: ReturnType<typeof vi.fn>; close: ReturnType<typeof vi.fn> } = {
    navigate: vi.fn(),
    copy: vi.fn(),
    notify: vi.fn(),
    request: vi.fn() as any,
    close: vi.fn(),
    picked: vi.fn()
  }
  const wrapper = mount(LauncherPanel, {
    props: { providers, context, effects, debounceMs: 0 },
    attachTo: document.body,
    global: { stubs: { Icon: true, NuxtLink: { template: '<a><slot /></a>' } } }
  })
  const input = wrapper.get('[data-testid="launcher-input"]')
  const type = async (value: string) => {
    await input.setValue(value)
    await flushPromises()
    await new Promise(r => setTimeout(r, 5))
    await flushPromises()
  }
  const key = async (k: string, init: KeyboardEventInit = {}) => {
    await input.trigger('keydown', { key: k, ...init })
    await flushPromises()
  }
  const selected = () => wrapper.find('[role="option"][aria-selected="true"]').text()
  return { wrapper, input, effects, type, key, selected }
}

describe('launcher keyboard model', () => {
  it('is a combobox whose active descendant is the selected option', async () => {
    const { input, type, key, wrapper } = setup()
    await type('op0')
    expect(input.attributes('role')).toBe('combobox')
    const listboxId = input.attributes('aria-controls')!
    expect(wrapper.get(`#${listboxId}`).attributes('role')).toBe('listbox')
    const first = input.attributes('aria-activedescendant')!
    expect(wrapper.get(`#${first}`).attributes('aria-selected')).toBe('true')
    await key('ArrowDown')
    expect(input.attributes('aria-activedescendant')).not.toBe(first)
    expect(wrapper.get('[data-testid="launcher-status"]').text()).toMatch(/results?/)
  })

  it('moves with the arrows (wrapping) and runs the primary action on Enter', async () => {
    const { key, type, selected, effects } = setup()
    await type('l01')
    expect(selected()).toContain('L01-OP010')
    await key('ArrowDown')
    await key('ArrowDown')
    expect(selected()).toContain('L01-OP030')
    await key('ArrowDown')
    expect(selected()).toContain('L01-OP010')
    await key('ArrowUp')
    await key('Enter')
    expect(effects.navigate).toHaveBeenCalledWith('/open/op30', { newTab: undefined })
    expect(effects.picked).toHaveBeenCalled()
    expect(effects.close).toHaveBeenCalled()
  })

  it('opens in a new tab with Ctrl+Enter and runs the secondary action with Shift+Enter', async () => {
    const { key, type, effects } = setup()
    await type('op020')
    await key('Enter', { ctrlKey: true })
    expect(effects.navigate).toHaveBeenLastCalledWith('/open/op20', { newTab: true })
    await key('Enter', { shiftKey: true })
    expect(effects.navigate).toHaveBeenLastCalledWith('/telemetry/op20', { newTab: undefined })
  })

  it('picks the n-th visible result with Alt+n', async () => {
    const { key, type, effects } = setup()
    await type('l01')
    await key('2', { altKey: true, code: 'Digit2' })
    expect(effects.navigate).toHaveBeenCalledWith('/open/op20', { newTab: undefined })
  })

  it('scopes with a keyword, completes one with Tab and leaves it with Backspace', async () => {
    const { key, type, wrapper, input } = setup()
    await type('t ')
    expect(wrapper.get('[data-testid="launcher-scope"]').text()).toContain('Tickets')
    expect((input.element as HTMLInputElement).value).toBe('')
    await key('Backspace')
    await flushPromises()
    expect(wrapper.find('[data-testid="launcher-scope"]').exists()).toBe(false)

    await type('s')
    await key('Tab')
    await flushPromises()
    expect(wrapper.get('[data-testid="launcher-scope"]').text()).toContain('Stations')
  })

  it('puts an exact ticket number on top, streamed in after the local results', async () => {
    const { type, selected } = setup()
    await type('TKT-000042')
    expect(selected()).toContain('Gripper fault')
  })

  it('opens the action panel with Tab, runs an entry, and Esc closes the panel before the launcher', async () => {
    const { key, type, wrapper, effects, input } = setup()
    await type('op030')
    await key('Tab')
    const menu = wrapper.get('[data-testid="launcher-actions"]')
    expect(menu.attributes('role')).toBe('menu')
    expect(input.attributes('aria-activedescendant')).toBe(menu.findAll('[role="menuitem"]')[0]!.attributes('id'))
    await key('ArrowDown')
    await key('ArrowDown')
    await key('Escape')
    expect(wrapper.find('[data-testid="launcher-actions"]').exists()).toBe(false)
    expect(effects.close).not.toHaveBeenCalled()
    await key('.', { ctrlKey: true })
    await key('ArrowDown')
    await key('ArrowDown')
    await key('Enter')
    expect(effects.copy).toHaveBeenCalledWith('op30', 'Copy ID')
    expect(effects.close).toHaveBeenCalled()
  })

  it('closes on Esc when nothing else is open', async () => {
    const { wrapper, effects } = setup()
    await wrapper.get('[data-testid="launcher"]').trigger('keydown', { key: 'Escape' })
    expect(effects.close).toHaveBeenCalled()
  })

  it('? lists keywords; Tab on a keyword row scopes the launcher', async () => {
    const { type, key, wrapper } = setup()
    await type('?')
    expect(wrapper.get('[data-testid="launcher-scope"]').text()).toContain('Help')
    expect(wrapper.text()).toContain('Tickets')
    await key('Tab')
    await flushPromises()
    await nextTick()
    expect(wrapper.get('[data-testid="launcher-scope"]').text()).not.toContain('Help')
  })

  it('says when there are no results', async () => {
    const { type, wrapper } = setup()
    await type('zzzzzz')
    expect(wrapper.get('[data-testid="launcher-empty"]').text()).toContain('No results')
  })
})

describe('launcher provider registry', () => {
  it('registers, replaces by id and unregisters', () => {
    const { providers } = useLauncherProviders()
    const a = { ...stations, id: 'test-a' }
    const off = registerLauncherProvider(a)
    expect(providers.value.some(p => p.id === 'test-a')).toBe(true)
    const b = { ...stations, id: 'test-a', label: 'B' }
    const offB = registerLauncherProvider(b)
    expect(providers.value.filter(p => p.id === 'test-a').map(p => p.label)).toEqual(['B'])
    // The replaced registration's cleanup must not remove the replacement.
    off()
    expect(providers.value.some(p => p === b)).toBe(true)
    offB()
    expect(providers.value.some(p => p.id === 'test-a')).toBe(false)
  })
})
