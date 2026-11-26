import { describe, it, expect, vi } from 'vitest'
import { mount } from '@vue/test-utils'
import { computed, ref } from 'vue'

/** The station's 3D model link and telemetry binding editors on a shared station (security review r9 B-1). */
const role = vi.hoisted(() => ({ value: 'engineer' }))
vi.mock('~/composables/useAuthSession', () => ({ useAuthSession: () => ({ userRole: computed(() => role.value) }) }))
vi.mock('~/composables/useRbacPermission', () => ({ useRbacPermission: () => ({ canManageEndpoints: ref(true) }) }))

const TwinPanel = (await import('~/components/machines/station/StationTwinPanel.vue')).default
const stubs = { ClientOnly: true, Machine3dDigitalTwin: true, StationModelLinkEditor: { template: '<div data-testid="model-editor" />' }, ComponentTelemetryBindingEditor: { template: '<div data-testid="binding-editor" />' } }
const mountPanel = (organizationId: string | null) => mount(TwinPanel, { props: { machine: { id: 'm-1', organizationId }, tree: null }, global: { stubs } })

describe('StationTwinPanel editors', () => {
  it('leaves the editors out on a shared station for an organisation user, with the reason', () => {
    const shared = mountPanel(null)
    expect(shared.find('[data-testid="model-editor"]').exists()).toBe(false)
    expect(shared.find('[data-testid="binding-editor"]').exists()).toBe(false)
    expect(shared.find('[data-testid="read-only-notice"]').text()).toContain('Shared station (no organisation)')
  })

  it('offers them on the organisation\'s own station, and to plant-wide viewers on a shared one', () => {
    const own = mountPanel('org-a')
    expect(own.find('[data-testid="model-editor"]').exists()).toBe(true)
    expect(own.find('[data-testid="binding-editor"]').exists()).toBe(true)
    role.value = 'system_admin'
    expect(mountPanel(null).find('[data-testid="binding-editor"]').exists()).toBe(true)
    role.value = 'engineer'
  })
})
