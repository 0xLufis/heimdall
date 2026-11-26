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

describe('ticket templates load failure (no invented list)', () => {
  let answer: () => Promise<unknown>
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    vi.stubGlobal('useHead', vi.fn())
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => (String(url).includes('/catalog') ? { revision: 0, revisions: [] } : answer())))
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

  it('shows the error with a retry instead of the built-in catalogue, and the list once it loads', { timeout: 30000 }, async () => {
    answer = async () => { throw Object.assign(new Error('502'), { statusCode: 502, data: { statusMessage: 'The Heimdall backend is not reachable.' } }) }
    const wrapper = await mountPage()
    const failure = wrapper.get('[data-testid="templates-load-failure"]')
    expect(failure.text()).toContain('Could not load the template list')
    expect(failure.text()).toContain('The Heimdall backend is not reachable.')
    // None of the built-in catalogue's codes is shown as if stored.
    expect(wrapper.text()).not.toMatch(/E-[A-Z]+-\d+/)
    expect(wrapper.find('[data-testid="templates-empty"]').exists()).toBe(false)

    answer = async () => ({ templates: [{ id: 't-1', errorCode: 'E-LIVE-01', category: 'Error', shortDescription: 'Live one', detailedDescription: '', defaultTags: [], targetKanbanState: 'Open' }] })
    await failure.findAll('button').find(b => b.text().includes('Try again'))!.trigger('click')
    await flushPromises()
    expect(wrapper.find('[data-testid="templates-load-failure"]').exists()).toBe(false)
    expect(wrapper.text()).toContain('E-LIVE-01')
  })

  it('says the access was refused for a 401 / 403, never "Forbidden" alone', { timeout: 30000 }, async () => {
    answer = async () => { throw Object.assign(new Error('403'), { statusCode: 403, statusMessage: 'Forbidden' }) }
    const wrapper = await mountPage()
    const failure = wrapper.get('[data-testid="templates-load-failure"]')
    expect(failure.text()).toContain('You do not have access to this template list')
    expect(failure.text()).toContain('signed-in users')
  })
})
