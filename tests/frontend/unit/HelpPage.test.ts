import { describe, it, expect, vi } from 'vitest'
import { mount } from '@vue/test-utils'

vi.stubGlobal('definePageMeta', () => {})
const { default: HelpPage } = await import('~/pages/dashboard/help.vue')

describe('Help page', () => {
  it('names each section once', () => {
    const wrapper = mount(HelpPage, { global: { stubs: { NuxtLink: { template: '<a><slot /></a>' } } } })
    expect(wrapper.text()).toContain('Heimdall Search & Global Navigation')
    expect(wrapper.text()).not.toMatch(/Heimdall Search Heimdall Search|Global Navigation Global Navigation/)
  })
})
