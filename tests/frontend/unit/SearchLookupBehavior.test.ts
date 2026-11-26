import { describe, it, expect, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import SearchableTargetCombobox from '../../../src/frontend/web/app/components/common/SearchableTargetCombobox.vue'
import MachineSearchCombobox from '../../../src/frontend/web/app/components/tickets/MachineSearchCombobox.vue'

describe('Search Functions - Lookup Behavior & Premature Save Prevention', () => {
  describe('SearchableTargetCombobox', () => {
    it('does NOT emit update:modelValue on the first character typed', async () => {
      const queryFn = vi.fn().mockResolvedValue([
        { id: '1', label: 'Siemens PLC' },
        { id: '2', label: 'Beckhoff IPC' }
      ])

      const wrapper = mount(SearchableTargetCombobox, {
        props: {
          modelValue: '',
          queryFn
        }
      })

      const input = wrapper.find('input')
      await input.setValue('S')

      // queryFn should be called to look up results
      expect(queryFn).toHaveBeenCalledWith('S')

      // Must NOT have emitted update:modelValue on the 1st character!
      expect(wrapper.emitted('update:modelValue')).toBeUndefined()

      // The input should display the typed search query
      expect((input.element as HTMLInputElement).value).toBe('S')

      // Clicking an item from the looked-up results should then emit update:modelValue
      const item = wrapper.find('li')
      expect(item.exists()).toBe(true)
      await item.trigger('click')

      expect(wrapper.emitted('update:modelValue')).toBeDefined()
      expect(wrapper.emitted('update:modelValue')?.[0]).toEqual(['Siemens PLC'])
    })

    it('does not mutate modelValue if user clicks outside without selecting', async () => {
      const wrapper = mount(SearchableTargetCombobox, {
        props: {
          modelValue: 'Original Machine',
          options: [
            { id: '1', label: 'Original Machine' },
            { id: '2', label: 'Other Machine' }
          ]
        }
      })

      const input = wrapper.find('input')
      await input.setValue('Oth')

      // modelValue should NOT be emitted
      expect(wrapper.emitted('update:modelValue')).toBeUndefined()

      // Simulate click outside
      document.body.dispatchEvent(new MouseEvent('click', { bubbles: true }))
      await wrapper.vm.$nextTick()

      // Still no update:modelValue emitted
      expect(wrapper.emitted('update:modelValue')).toBeUndefined()
    })
  })

  describe('MachineSearchCombobox', () => {
    const flush = () => new Promise(resolve => setTimeout(resolve, 0))

    it('does NOT emit update:modelValue or update:stationName when user types first character', async () => {
      vi.stubGlobal('$fetch', vi.fn(async () => [
        { id: 'm-1', name: 'L01-OP10', displayName: 'Line 01 Station 10', customIdentifier: 'L01-OP10' },
        { id: 'm-2', name: 'L02-OP20', displayName: 'Line 02 Station 20', customIdentifier: 'L02-OP20' }
      ]))
      const wrapper = mount(MachineSearchCombobox, {
        props: {
          modelValue: '',
          stationName: ''
        }
      })

      const input = wrapper.find('input')
      await input.setValue('L')

      // Must NOT emit update:modelValue or update:stationName on typing 1 character
      expect(wrapper.emitted('update:modelValue')).toBeUndefined()
      expect(wrapper.emitted('update:stationName')).toBeUndefined()

      // Suggestions should appear and be filtered
      const list = wrapper.findAll('li')
      expect(list.length).toBeGreaterThan(0)

      // Select first item
      await list[0].trigger('click')
      // The value is the machine id (what the backend stores), the name travels separately (ui-review A1).
      expect(wrapper.emitted('update:modelValue')?.at(-1)).toEqual(['m-1'])
      expect(wrapper.emitted('update:stationName')?.at(-1)).toEqual(['Line 01 Station 10'])
      vi.unstubAllGlobals()
    })

    it('resolves an identifier, handle or id given as value to the machine id, and clears an unknown one', async () => {
      vi.stubGlobal('$fetch', vi.fn(async () => [
        { id: 'm-1', name: 'L01-OP10', displayName: 'Line 01 Station 10', customIdentifier: 'L01-OP10' },
        { id: 'm-2', name: 'Cell 20', customIdentifier: 'L02-OP20', pinnedObjectHandle: 'node-op20' }
      ]))
      try {
        const byIdentifier = mount(MachineSearchCombobox, { props: { modelValue: 'l02-op20' } })
        await flush()
        expect(byIdentifier.emitted('update:modelValue')?.at(-1)).toEqual(['m-2'])
        expect((byIdentifier.emitted('select')?.at(-1)?.[0] as any)?.id).toBe('m-2')

        const byHandle = mount(MachineSearchCombobox, { props: { modelValue: 'node-op20' } })
        await flush()
        expect(byHandle.emitted('update:modelValue')?.at(-1)).toEqual(['m-2'])

        const byId = mount(MachineSearchCombobox, { props: { modelValue: 'm-1' } })
        await flush()
        expect(byId.emitted('update:modelValue')).toBeUndefined()
        expect((byId.find('input').element as HTMLInputElement).value).toBe('L01-OP10')

        const unknown = mount(MachineSearchCombobox, { props: { modelValue: 'NOPE-1' } })
        await flush()
        expect(unknown.emitted('update:modelValue')?.at(-1)).toEqual([''])
      } finally {
        vi.unstubAllGlobals()
      }
    })

    it('says the machine list failed instead of offering invented machines', async () => {
      vi.stubGlobal('$fetch', vi.fn(async () => { throw new Error('502') }))
      try {
        const wrapper = mount(MachineSearchCombobox, { props: { modelValue: '', stationName: '' } })
        await flush()
        await wrapper.find('input').trigger('focus')
        await flush()
        expect(wrapper.findAll('li')).toHaveLength(0)
        expect(wrapper.find('[data-testid="machine-list-error"]').exists()).toBe(true)
        expect(wrapper.text()).not.toContain('OP10 Machining Cell')
      } finally {
        vi.unstubAllGlobals()
      }
    })

    it('shows that no machines are registered when the list is empty', async () => {
      vi.stubGlobal('$fetch', vi.fn(async () => []))
      try {
        const wrapper = mount(MachineSearchCombobox, { props: { modelValue: '', stationName: '' } })
        await flush()
        await wrapper.find('input').trigger('focus')
        await flush()
        expect(wrapper.findAll('li')).toHaveLength(0)
        expect(wrapper.text()).toContain('No machines are registered.')
      } finally {
        vi.unstubAllGlobals()
      }
    })
  })
})
