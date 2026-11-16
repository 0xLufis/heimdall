import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { CircularBuffer } from '~/utils/CircularBuffer'
import Sparkline from '~/components/charts/Sparkline.vue'

describe('CircularBuffer sample times', () => {
  it('keeps the time of every sample in step with its value', () => {
    const buffer = new CircularBuffer(3)
    buffer.push(1, 1000)
    buffer.push(2, 2000)
    buffer.push(3, 9000)
    buffer.push(4, 10000)
    expect(Array.from(buffer.toArray())).toEqual([2, 3, 4])
    expect(Array.from(buffer.timesArray())).toEqual([2000, 9000, 10000])
    buffer.clear()
    expect(buffer.timesArray()).toHaveLength(0)
  })
})


describe('Sparkline', () => {
  it('draws nothing but the baseline until there are two samples', async () => {
    const buffer = new CircularBuffer(10)
    const wrapper = mount(Sparkline, { props: { buffer, revision: 0, label: 'Vibration' } })
    expect(wrapper.find('path').exists()).toBe(false)
    expect(wrapper.find('svg').attributes('aria-label')).toContain('not enough samples')
    buffer.push(1, 1000)
    buffer.push(2, 2000)
    await wrapper.setProps({ revision: 2 })
    expect(wrapper.find('path').exists()).toBe(true)
    wrapper.unmount()
  })

  it('places samples by arrival time and does not bridge a pause', async () => {
    const buffer = new CircularBuffer(10)
    ;[0, 1, 2, 3].forEach(s => buffer.push(10 + s, s * 1000))
    ;[60, 61].forEach(s => buffer.push(20, s * 1000))
    const wrapper = mount(Sparkline, { props: { buffer, revision: 6, stale: true } })
    const d = wrapper.find('path').attributes('d')!
    expect((d.match(/M/g) ?? []).length).toBe(2)
    expect(wrapper.find('g').attributes('opacity')).toBe('0.4')
    expect(wrapper.find('svg').attributes('aria-label')).toContain('6 samples over 61 s')
    wrapper.unmount()
  })
})
