import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import InventoryTable from '../../../src/frontend/web/app/components/dashboard/InventoryTable.vue'
import { vCtx, getContextData } from '../../../src/frontend/web/app/utils/contextMenuDirective'

const parts = (n: number) => Array.from({ length: n }, (_, i) => ({
  id: `part-${i}`,
  customIdentifier: `HW-${String(i).padStart(5, '0')}`,
  name: `Part ${i}`,
  category: i % 7 === 0 ? 'Software' : 'Hardware',
  quantity: i % 5,
  minQuantity: 1,
  priceEur: 10 + i
}))

const mountTable = (items: any[], selectedId?: string) => mount(InventoryTable, {
  props: { items, selectedId },
  global: {
    stubs: { NuxtLink: { template: '<a><slot /></a>' } },
    directives: { ctx: vCtx }
  },
  attachTo: document.body
})

describe('InventoryTable windowing', () => {
  it('renders a bounded number of rows for a large registry, the spacer standing in for the rest', async () => {
    const wrapper = mountTable(parts(10_000))
    await nextTick()
    const rows = wrapper.findAll('tbody tr[data-virtual-row]')
    expect(rows.length).toBeGreaterThan(0)
    expect(rows.length).toBeLessThan(60)
    expect(rows[0]!.text()).toContain('HW-00000')
    const spacer = wrapper.findAll('tbody tr[aria-hidden="true"]')
    expect(spacer.length).toBe(1) // bottom spacer only, at the top of the list
    expect(parseFloat((spacer[0]!.element as HTMLElement).style.height)).toBeGreaterThan(9_000 * 50)
    wrapper.unmount()
  })

  it('keeps selection, row actions and the context-menu binding on the rendered rows', async () => {
    const wrapper = mountTable(parts(500), 'part-1')
    await nextTick()
    const rows = wrapper.findAll('tbody tr[data-virtual-row]')
    expect(rows[1]!.classes()).toContain('bg-primary/10')
    expect(rows[0]!.classes()).not.toContain('bg-primary/10')

    await rows[2]!.trigger('click')
    expect((wrapper.emitted('select')?.[0]?.[0] as any)?.id).toBe('part-2')

    // A row action does not also select the row (which would reset the inspector tab).
    await rows[3]!.find('button[title="Dispatch part"]').trigger('click')
    expect((wrapper.emitted('use')?.[0]?.[0] as any)?.id).toBe('part-3')
    expect(wrapper.emitted('select')).toHaveLength(1)

    expect(getContextData(rows[4]!.element)?.entityType).toBe('inventory')
    wrapper.unmount()
  })

  it('shows every row of a short list without spacers', async () => {
    const wrapper = mountTable(parts(12))
    await nextTick()
    expect(wrapper.findAll('tbody tr[data-virtual-row]')).toHaveLength(12)
    expect(wrapper.findAll('tbody tr[aria-hidden="true"]')).toHaveLength(0)
    wrapper.unmount()
  })
})
