import { describe, it, expect } from 'vitest'
import { mount } from '@vue/test-utils'
import { defineComponent, h } from 'vue'
import BreadcrumbCustom from '~/components/base/BreadcrumbCustom.vue'
import { Breadcrumb, BreadcrumbItem, BreadcrumbLink, BreadcrumbList, BreadcrumbPage, BreadcrumbSeparator } from '~/components/ui/breadcrumb'
import { SegmentedControl } from '~/components/ui/segmented-control'

/** Phone-width layout rules from the UI review r8 (G3, G4); class assertions, since jsdom has no layout. */
const Icon = defineComponent({ render: () => h('svg') })
const NuxtLink = defineComponent({ props: ['to'], setup: (p, { slots, attrs }) => () => h('a', { ...attrs, href: String(p.to) }, slots.default?.()) })

describe('breadcrumb on a phone', () => {
  const links = [
    { title: 'Home', href: '/' },
    { title: 'Dashboard', href: '/dashboard' },
    { title: 'Telemetry', href: '/dashboard/telemetry' },
    { title: 'Telemetry templates', href: '/dashboard/telemetry/templates' }
  ]
  const mountTrail = () => mount(BreadcrumbCustom, {
    props: { links },
    global: {
      components: { Breadcrumb, BreadcrumbItem, BreadcrumbLink, BreadcrumbList, BreadcrumbPage, BreadcrumbSeparator },
      stubs: { NuxtLink, Icon: true }
    }
  })

  it('shows a back arrow to the parent and the current level only, on one line', () => {
    const wrapper = mountTrail()
    const back = wrapper.get('[data-testid="breadcrumb-back"]')
    expect(back.attributes('href')).toBe('/dashboard/telemetry')
    expect(back.attributes('aria-label')).toBe('Back to Telemetry')
    expect(back.element.closest('li')!.className).toContain('sm:hidden')
    const items = wrapper.findAll('li[data-slot="breadcrumb-item"]').filter(li => !li.find('[data-testid="breadcrumb-back"]').exists())
    expect(items.slice(0, -1).every(li => li.classes().includes('max-sm:hidden'))).toBe(true)
    expect(items.at(-1)!.classes()).not.toContain('max-sm:hidden')
    expect(wrapper.get('ol').classes()).toContain('flex-nowrap')
  })
})

describe('segmented control on a phone', () => {
  it('compactOnPhone keeps each label as screen-reader text and tooltip', () => {
    const wrapper = mount(SegmentedControl, {
      props: { modelValue: 'table', compactOnPhone: true, ariaLabel: 'View', options: [{ value: 'table', label: 'Table', icon: Icon }, { value: 'machines', label: 'Cards', icon: Icon }] }
    })
    const first = wrapper.findAll('button')[0]!
    expect(first.attributes('title')).toBe('Table')
    expect(first.get('span').classes()).toContain('max-sm:sr-only')
    expect(first.text()).toBe('Table')
  })
})
