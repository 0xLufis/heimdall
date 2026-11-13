import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { defineComponent, h, nextTick, ref } from 'vue'
import { incrementalLimit, useIncrementalList } from '../../../src/frontend/web/app/composables/useIncrementalList'

describe('incrementalLimit', () => {
  it('is whole pages, at least one page, at most the list', () => {
    expect(incrementalLimit(229, 1, 50)).toBe(50)
    expect(incrementalLimit(229, 4, 50)).toBe(200)
    expect(incrementalLimit(229, 5, 50)).toBe(229)
    expect(incrementalLimit(10, 1, 50)).toBe(10)
    expect(incrementalLimit(0, 3, 50)).toBe(0)
    expect(incrementalLimit(100, 0, 50)).toBe(50)
  })
})

describe('useIncrementalList', () => {
  const setup = (items: ReturnType<typeof ref<number[]>>, resetKey?: () => unknown) => {
    let api: ReturnType<typeof useIncrementalList<number>> | undefined
    const Host = defineComponent({
      setup() {
        api = useIncrementalList(() => items.value ?? [], { pageSize: 20, resetKey })
        return () => h('div')
      }
    })
    const wrapper = mount(Host)
    return { wrapper, api: api! }
  }

  it('shows one page, then one more per showMore, until the list is exhausted', () => {
    const items = ref(Array.from({ length: 45 }, (_, i) => i))
    const { wrapper, api } = setup(items)
    expect(api.visible.value).toHaveLength(20)
    expect(api.remaining.value).toBe(25)
    api.showMore()
    expect(api.visible.value).toHaveLength(40)
    api.showMore()
    expect(api.visible.value).toHaveLength(45)
    expect(api.remaining.value).toBe(0)
    api.showMore() // no-op at the end
    expect(api.visible.value).toHaveLength(45)
    wrapper.unmount()
  })

  it('keeps the shown pages across live updates of the list and starts over when the reset key changes', async () => {
    const items = ref(Array.from({ length: 100 }, (_, i) => i))
    const filter = ref('all')
    const { wrapper, api } = setup(items, () => filter.value)
    api.showMore()
    items.value = [999, ...items.value] // a ticket arrives
    expect(api.visible.value).toHaveLength(40)
    expect(api.visible.value[0]).toBe(999)
    filter.value = 'open'
    await nextTick()
    expect(api.visible.value).toHaveLength(20)
    wrapper.unmount()
  })

  it('returns the list itself when it fits in the shown pages', () => {
    const list = [1, 2, 3]
    const items = ref(list)
    const { wrapper, api } = setup(items)
    expect(api.visible.value).toEqual(list)
    wrapper.unmount()
  })
})
