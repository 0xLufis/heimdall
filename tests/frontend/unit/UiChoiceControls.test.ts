import { describe, it, expect } from 'vitest'
import { mount, flushPromises } from '@vue/test-utils'
import { nextTick } from 'vue'
import SegmentedControl from '../../../src/frontend/web/app/components/ui/segmented-control/SegmentedControl.vue'
import ChipGroup from '../../../src/frontend/web/app/components/ui/chip/ChipGroup.vue'
import Chip from '../../../src/frontend/web/app/components/ui/chip/Chip.vue'
import Switch from '../../../src/frontend/web/app/components/ui/switch/Switch.vue'
import SearchableSelect from '../../../src/frontend/web/app/components/ui/searchable-select/SearchableSelect.vue'
import { nextEnabledIndex } from '../../../src/frontend/web/app/lib/choice'

const priorities = [
  { value: 'Low', label: 'Low' },
  { value: 'Medium', label: 'Medium', testId: 'prio-medium' },
  { value: 'High', label: 'High', tone: 'warning' as const },
  { value: 'Critical', label: 'Critical', tone: 'danger' as const, disabled: true },
]

describe('SegmentedControl', () => {
  it('exposes a radio group with exactly one checked option and one tab stop', () => {
    const wrapper = mount(SegmentedControl, { props: { modelValue: 'Medium', options: priorities, ariaLabel: 'Priority' } })
    expect(wrapper.attributes('role')).toBe('radiogroup')
    expect(wrapper.attributes('aria-label')).toBe('Priority')
    const radios = wrapper.findAll('[role="radio"]')
    expect(radios.map(r => r.attributes('aria-checked'))).toEqual(['false', 'true', 'false', 'false'])
    expect(radios.map(r => r.attributes('tabindex'))).toEqual(['-1', '0', '-1', '-1'])
    expect(wrapper.find('[data-testid="prio-medium"]').exists()).toBe(true)
  })

  it('emits the clicked value, not the current one again, and skips disabled options', async () => {
    const wrapper = mount(SegmentedControl, { props: { modelValue: 'Medium', options: priorities } })
    const radios = wrapper.findAll('[role="radio"]')
    await radios[1]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toBeUndefined()
    await radios[3]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toBeUndefined()
    await radios[2]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([['High']])
    expect(wrapper.emitted('change')).toEqual([['High']])
  })

  it('moves the selection with the arrow keys, wrapping past disabled options', async () => {
    const wrapper = mount(SegmentedControl, { props: { modelValue: 'High', options: priorities }, attachTo: document.body })
    const radios = wrapper.findAll('[role="radio"]')
    await radios[2]!.trigger('keydown', { key: 'ArrowRight' })
    expect(wrapper.emitted('update:modelValue')?.[0]).toEqual(['Low'])
    expect(document.activeElement).toBe(radios[0]!.element)
    await radios[2]!.trigger('keydown', { key: 'ArrowLeft' })
    expect(wrapper.emitted('update:modelValue')?.[1]).toEqual(['Medium'])
    await radios[2]!.trigger('keydown', { key: 'Home' })
    expect(wrapper.emitted('update:modelValue')?.[2]).toEqual(['Low'])
    wrapper.unmount()
  })

  it('gives the first enabled option the tab stop when nothing is selected, and names icon-only segments', () => {
    const wrapper = mount(SegmentedControl, {
      props: { modelValue: undefined, iconOnly: true, options: [{ value: 'a', label: 'Board', disabled: true }, { value: 'b', label: 'List' }] },
    })
    const radios = wrapper.findAll('[role="radio"]')
    expect(radios.map(r => r.attributes('tabindex'))).toEqual(['-1', '0'])
    expect(radios[1]!.attributes('aria-label')).toBe('List')
    expect(radios[1]!.text()).toBe('')
  })

  it('does nothing while disabled', async () => {
    const wrapper = mount(SegmentedControl, { props: { modelValue: 'Low', options: priorities, disabled: true } })
    await wrapper.findAll('[role="radio"]')[1]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toBeUndefined()
  })

  it('handles non-string values (null as "all", booleans)', async () => {
    const wrapper = mount(SegmentedControl, {
      props: { modelValue: null, options: [{ value: null, label: 'All' }, { value: true, label: 'On' }, { value: false, label: 'Off' }] },
    })
    expect(wrapper.findAll('[role="radio"]')[0]!.attributes('aria-checked')).toBe('true')
    await wrapper.findAll('[role="radio"]')[2]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([[false]])
  })
})

describe('ChipGroup', () => {
  const statuses = [
    { value: 'all', label: 'All' },
    { value: 'open', label: 'Open', count: 4 },
    { value: 'closed', label: 'Closed' },
  ]

  it('single mode is a radio group that selects one value', async () => {
    const wrapper = mount(ChipGroup, { props: { modelValue: 'all', options: statuses, ariaLabel: 'Status' } })
    expect(wrapper.attributes('role')).toBe('radiogroup')
    const chips = wrapper.findAll('[data-slot="chip"]')
    expect(chips[0]!.attributes('aria-checked')).toBe('true')
    expect(chips[1]!.text()).toContain('4')
    await chips[1]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([['open']])
    await chips[0]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toHaveLength(1)
  })

  it('single mode clears to emptyValue only when deselectable', async () => {
    const wrapper = mount(ChipGroup, { props: { modelValue: 'open', options: statuses, deselectable: true, emptyValue: '' } })
    await wrapper.findAll('[data-slot="chip"]')[1]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([['']])
  })

  it('single mode follows the arrow keys', async () => {
    const wrapper = mount(ChipGroup, { props: { modelValue: 'closed', options: statuses }, attachTo: document.body })
    await wrapper.findAll('[data-slot="chip"]')[2]!.trigger('keydown', { key: 'ArrowRight' })
    expect(wrapper.emitted('update:modelValue')).toEqual([['all']])
    wrapper.unmount()
  })

  it('multiple mode toggles membership and uses aria-pressed', async () => {
    const wrapper = mount(ChipGroup, { props: { modelValue: ['open'], multiple: true, options: statuses } })
    expect(wrapper.attributes('role')).toBe('group')
    const chips = wrapper.findAll('[data-slot="chip"]')
    expect(chips.map(c => c.attributes('aria-pressed'))).toEqual(['false', 'true', 'false'])
    expect(chips.every(c => c.attributes('tabindex') === '0')).toBe(true)
    await chips[2]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')?.[0]).toEqual([['open', 'closed']])
    await chips[1]!.trigger('click')
    expect(wrapper.emitted('update:modelValue')?.[1]).toEqual([[]])
  })
})

describe('Chip and Switch', () => {
  it('Chip toggles a boolean and reports it as pressed', async () => {
    const wrapper = mount(Chip, { props: { modelValue: false }, slots: { default: 'Only mine' } })
    expect(wrapper.attributes('aria-pressed')).toBe('false')
    await wrapper.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([[true]])
  })

  it('Switch is a role=switch that toggles, and stays put when disabled', async () => {
    const wrapper = mount(Switch, { props: { modelValue: true } })
    expect(wrapper.attributes('role')).toBe('switch')
    expect(wrapper.attributes('aria-checked')).toBe('true')
    await wrapper.trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([[false]])

    const off = mount(Switch, { props: { modelValue: false, disabled: true } })
    await off.trigger('click')
    expect(off.emitted('update:modelValue')).toBeUndefined()
  })
})

describe('nextEnabledIndex', () => {
  it('wraps and skips disabled entries', () => {
    const opts = [{}, { disabled: true }, {}, { disabled: true }]
    expect(nextEnabledIndex(opts, 0, 1)).toBe(2)
    expect(nextEnabledIndex(opts, 2, 1)).toBe(0)
    expect(nextEnabledIndex(opts, 0, -1)).toBe(2)
    expect(nextEnabledIndex([{ disabled: true }], 0, 1)).toBe(0)
  })
})

describe('SearchableSelect', () => {
  const stations = [
    { id: 'st-1', label: 'Laser Welder', sublabel: 'Line 1' },
    { id: 'st-2', label: 'Press Brake', sublabel: 'Line 2' },
    { id: 'st-3', label: 'Lackieranlage Süd', sublabel: 'Line 2', disabled: true },
  ]


  async function openSelect(props: Record<string, unknown>) {
    const wrapper = mount(SearchableSelect, { props: { options: stations, ...props }, attachTo: document.body })
    await wrapper.find('[role="combobox"]').trigger('click')
    await flushPromises()
    await nextTick()
    return wrapper
  }
  const rows = () => Array.from(document.querySelectorAll<HTMLElement>('[role="option"]'))
  const input = () => document.querySelector<HTMLInputElement>('input[role="searchbox"]')!
  async function type(text: string) {
    input().value = text
    input().dispatchEvent(new Event('input'))
    await nextTick()
  }
  async function press(key: string) {
    input().dispatchEvent(new KeyboardEvent('keydown', { key, bubbles: true }))
    await nextTick()
  }

  it('shows the selected label, or the placeholder when empty', () => {
    const wrapper = mount(SearchableSelect, { props: { options: stations, modelValue: 'st-2', placeholder: 'Select station' } })
    expect(wrapper.find('[role="combobox"]').text()).toBe('Press Brake')
    const empty = mount(SearchableSelect, { props: { options: stations, modelValue: '', placeholder: 'Select station' } })
    expect(empty.find('[role="combobox"]').text()).toBe('Select station')
  })

  it('filters by label, sublabel and id, ignoring case and accents', async () => {
    const wrapper = await openSelect({ modelValue: null })
    expect(rows()).toHaveLength(3)
    await type('line 2')
    expect(rows().map(r => r.textContent)).toEqual([expect.stringContaining('Press Brake'), expect.stringContaining('Lackieranlage')])
    await type('sud')
    expect(rows()).toHaveLength(1)
    await type('ST-1')
    expect(rows()[0]!.textContent).toContain('Laser Welder')
    await type('zzz')
    expect(rows()).toHaveLength(0)
    expect(document.body.textContent).toContain('No matches')
    wrapper.unmount()
  })

  it('selects with the keyboard and emits the option id', async () => {
    const wrapper = await openSelect({ modelValue: null })
    await press('ArrowDown')
    await press('Enter')
    expect(wrapper.emitted('update:modelValue')).toEqual([['st-2']])
    wrapper.unmount()
  })

  it('selects by click, but not a disabled option', async () => {
    const wrapper = await openSelect({ modelValue: null })
    rows()[2]!.click()
    expect(wrapper.emitted('update:modelValue')).toBeUndefined()
    rows()[0]!.click()
    expect(wrapper.emitted('update:modelValue')).toEqual([['st-1']])
    wrapper.unmount()
  })

  it('offers typed text only with allowCustom', async () => {
    const strict = await openSelect({ modelValue: null })
    await type('Brand new')
    await press('Enter')
    expect(strict.emitted('update:modelValue')).toBeUndefined()
    strict.unmount()

    const free = await openSelect({ modelValue: null, allowCustom: true })
    await type('Brand new')
    expect(rows().at(-1)!.textContent).toContain('Brand new')
    await press('Enter')
    expect(free.emitted('update:modelValue')).toEqual([['Brand new']])
    free.unmount()
  })

  it('clears to emptyValue when clearable', async () => {
    const wrapper = mount(SearchableSelect, { props: { options: stations, modelValue: 'st-1', clearable: true, emptyValue: '' } })
    await wrapper.find('button[aria-label="Clear selection"]').trigger('click')
    expect(wrapper.emitted('update:modelValue')).toEqual([['']])
    const fixed = mount(SearchableSelect, { props: { options: stations, modelValue: 'st-1' } })
    expect(fixed.find('button[aria-label="Clear selection"]').exists()).toBe(false)
  })

  it('caps the rendered rows and says how many are hidden', async () => {
    const many = Array.from({ length: 30 }, (_, i) => ({ id: i, label: `Station ${i}` }))
    const wrapper = await openSelect({ modelValue: null, options: many, maxVisible: 10 })
    expect(rows()).toHaveLength(10)
    expect(document.body.textContent).toContain('20 more')
    wrapper.unmount()
  })
})
