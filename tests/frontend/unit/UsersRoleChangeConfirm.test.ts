import { describe, it, expect, vi, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { computed, defineComponent, h, onMounted, ref, watch } from 'vue'
import { createRouter, createMemoryHistory, useRoute, useRouter } from 'vue-router'

/**
 * Users page: a role picked in a row is not saved until the administrator confirms a dialog naming the user and
 * both roles; cancelling saves nothing; the toast names the role by its label, not its id (round 3 UI review).
 */
const toast = vi.hoisted(() => ({ success: vi.fn(), error: vi.fn() }))
vi.mock('vue-sonner', () => ({ toast }))
const setRole = vi.hoisted(() => vi.fn(async () => ({ error: null })))
vi.mock('~/utils/auth-client', () => ({ authClient: { admin: { setRole, banUser: vi.fn(), unbanUser: vi.fn() } } }))
vi.mock('~/composables/useAuthSession', () => ({ useAuthSession: () => ({ userRole: ref('system_admin') }) }))
vi.mock('~/composables/useRbacPermission', () => ({ useRbacPermission: () => ({ isSystemAdmin: ref(true) }) }))
vi.mock('~/components/common/ConfirmActionDialog.vue', () => ({
  default: defineComponent({
    name: 'ConfirmActionDialog', props: ['open', 'title', 'description', 'confirmLabel'], emits: ['update:open', 'confirm'],
    setup: (p, { emit }) => () => p.open
      ? h('div', { 'data-confirm': '' }, [h('p', p.title), h('p', p.description), h('button', { 'data-yes': '', onClick: () => emit('confirm') }, p.confirmLabel), h('button', { 'data-no': '', onClick: () => emit('update:open', false) }, 'Cancel')])
      : null
  })
}))

const UserTable = defineComponent({
  name: 'DashboardUserTable', props: ['users', 'roles', 'loading'], emits: ['update-role', 'ban-user', 'unban-user'],
  setup: (_p, { emit }) => () => h('button', { 'data-pick': '', onClick: () => emit('update-role', 'u-1', 'shift_leader') }, 'pick')
})

const mountPage = async () => {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] })
  await router.push('/dashboard/users')
  await router.isReady()
  const page = (await import('~/pages/dashboard/users/index.vue')).default
  const wrapper = mount(page, {
    global: { plugins: [router], stubs: { DashboardUserTable: UserTable, NuxtLink: true, InviteUserDialog: true, SkeletonTable: true, RbacButton: true } }
  })
  await flushPromises()
  await flushPromises()
  return wrapper
}

beforeEach(() => {
  setRole.mockClear()
  toast.success.mockClear()
  // Nuxt auto-imports the page uses.
  vi.stubGlobal('definePageMeta', vi.fn())
  Object.entries({ ref, computed, watch, onMounted, useRoute, useRouter }).forEach(([k, v]) => vi.stubGlobal(k, v))
  vi.stubGlobal('$fetch', vi.fn(async () => ({ success: true, users: [{ id: 'u-1', name: 'Mia Mohs', email: 'mia@plant.test', role: 'operator', banned: false }] })))
})

describe('users page role change', () => {
  it('asks first, naming the user and both roles; cancel saves nothing', { timeout: 30000 }, async () => {
    const wrapper = await mountPage()
    await wrapper.get('[data-pick]').trigger('click')
    expect(setRole).not.toHaveBeenCalled()
    const dialog = wrapper.get('[data-confirm]').text()
    expect(dialog).toContain('Change the role of Mia Mohs?')
    expect(dialog).toContain('From Operator to Shift Leader.')
    await wrapper.get('[data-no]').trigger('click')
    expect(wrapper.find('[data-confirm]').exists()).toBe(false)
    expect(setRole).not.toHaveBeenCalled()
  })

  it('saves on confirm and names the role by its label in the toast', { timeout: 30000 }, async () => {
    const wrapper = await mountPage()
    await wrapper.get('[data-pick]').trigger('click')
    await wrapper.get('[data-yes]').trigger('click')
    await flushPromises()
    expect(setRole).toHaveBeenCalledWith({ userId: 'u-1', role: 'shift_leader' })
    expect(toast.success).toHaveBeenCalledWith('Mia Mohs is now Shift Leader.')
    expect(wrapper.find('[data-confirm]').exists()).toBe(false)
  })
})
