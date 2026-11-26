import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import { createRouter, createMemoryHistory } from 'vue-router'

/** Ticket templates with no profile (UI review r8 F1): an empty state with the way forward, not a blank area. */
const NuxtLink = defineComponent({ props: ['to'], setup: (p, { slots }) => () => h('a', { href: String(p.to) }, slots.default?.()) })

describe('ticket templates empty state', () => {
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useHead', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async () => ({ templates: [], revisions: [] })))
  })
  afterEach(() => { vi.unstubAllGlobals() })

  const mountPage = async () => {
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:pathMatch(.*)*', component: { render: () => null } }] })
    await router.push('/dashboard/tickets/templates')
    await router.isReady()
    const { default: Page } = await import('~/pages/dashboard/tickets/templates/index.vue')
    const wrapper = mount(Page, { global: { plugins: [router], stubs: { NuxtLink, Icon: true } } })
    await flushPromises()
    return wrapper
  }

  it('offers the standard catalogue and a new template when there are none', { timeout: 30000 }, async () => {
    const wrapper = await mountPage()
    const empty = wrapper.get('[data-testid="templates-empty"]')
    expect(empty.text()).toContain('No ticket templates yet')
    expect(empty.text()).toContain('Import standard catalogue')
    expect(empty.text()).toContain('New template')
  })

  it('says "no match" with a way back when a filter is set', { timeout: 30000 }, async () => {
    const wrapper = await mountPage()
    ;(wrapper.vm as any).searchQuery = 'nothing-like-this'
    await flushPromises()
    await new Promise(r => setTimeout(r, 400))
    await flushPromises()
    expect(wrapper.get('[data-testid="templates-empty-filtered"]').text()).toContain('No templates match these filters')
    await wrapper.get('[data-testid="templates-empty-filtered"] button').trigger('click')
    expect((wrapper.vm as any).searchQuery).toBe('')
  })
})
