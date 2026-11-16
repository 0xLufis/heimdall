import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { nextTick } from 'vue'
import TicketTrendChart from '~/components/dashboard/TicketTrendChart.vue'

describe('TicketTrendChart', () => {
  const days = (counts: Array<[number, number]>) => counts.map(([opened, resolved], i) => ({ date: `2026-11-${String(10 + i).padStart(2, '0')}`, opened, resolved }))
  const axisLabels = (wrapper: ReturnType<typeof mount>) =>
    wrapper.findAll('svg text').map(t => t.text()).filter(t => /^[\d,]+$/.test(t))

  it('labels the count axis with distinct whole numbers', async () => {
    const one = mount(TicketTrendChart, { props: { days: days([[0, 0], [1, 0], [0, 1]]) } })
    await nextTick()
    expect(axisLabels(one)).toEqual(['0', '1'])
    one.unmount()
    const five = mount(TicketTrendChart, { props: { days: days([[5, 2], [3, 3]]) } })
    expect(axisLabels(five)).toEqual(['0', '2', '4', '6'])
    expect(five.text()).toContain('days in UTC')
    five.unmount()
  })

  it('says so when nothing happened instead of showing an empty frame', () => {
    const empty = mount(TicketTrendChart, { props: { days: days([[0, 0], [0, 0]]) } })
    expect(empty.find('[data-testid="trend-empty"]').exists()).toBe(true)
    expect(empty.findAll('path.bar-opened').every(p => !p.attributes('d'))).toBe(true)
    empty.unmount()
  })
})
