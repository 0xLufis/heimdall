import { describe, it, expect, vi, beforeAll, beforeEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { ref } from 'vue'
import type { LuaScriptRecord } from '~/types/lua'

/**
 * Lua scripts page (flow review r9 E11): a starter template starts a new script instead of overwriting the selected
 * one, a script can be enabled / disabled, and delete asks in the project's dialog (no native confirm()).
 */
const routeState = { path: '/dashboard/scripts', name: 'scripts', params: {}, query: { script: 's1' } as Record<string, unknown> }
const replace = vi.fn()
vi.mock('vue-router', () => ({ useRoute: () => routeState, useRouter: () => ({ replace, push: vi.fn() }) }))
vi.mock('~/utils/apiV1', () => ({ apiV1: vi.fn(async () => []) }))
vi.mock('vue-sonner', () => ({ toast: Object.assign(vi.fn(), { success: vi.fn(), error: vi.fn(), info: vi.fn() }) }))
vi.mock('~/composables/useAuthSession', () => ({ useAuthSession: () => ({ userRole: ref('admin') }) }))
vi.mock('~/composables/useLuaAccess', () => ({
  useLuaAccess: () => ({ listForScript: vi.fn(async () => []), onChanged: () => () => {} }),
  useLuaApprovalCount: () => ({ ensureLoaded: vi.fn(), count: ref(0) })
}))
vi.mock('~/composables/useBrowserLua', () => ({ useBrowserLua: () => ({ runInBrowser: vi.fn() }) }))
const script: LuaScriptRecord = {
  id: 's1', name: 'NV Demo - SLA Risk Report', description: 'Reports SLA risk', triggerType: 'Manual', code: 'print(1)', isActive: true
} as LuaScriptRecord
const lua = vi.hoisted(() => ({ saveScript: vi.fn(), deleteScript: vi.fn(async () => {}) }))
vi.mock('~/composables/useLuaExtensions', () => ({
  useLuaExtensions: () => ({
    scripts: ref([script]), loading: ref(false), executing: ref(false), error: ref(''), listRefused: ref(false), lastExecutionResult: ref(null),
    fetchScripts: vi.fn(async () => {}), testExecute: vi.fn(), ...lua
  })
}))

describe('Lua scripts page (E11)', () => {
  let Page: any
  beforeAll(async () => {
    vi.stubGlobal('definePageMeta', vi.fn())
    Page = (await import('~/pages/dashboard/scripts/index.vue')).default
  }, 60_000)
  beforeEach(() => {
    vi.stubGlobal('definePageMeta', vi.fn())
    replace.mockClear()
    lua.saveScript.mockImplementation(async (payload: any) => ({ ...payload, id: payload.id ?? 'new-id' }))
  })

  const mountPage = async () => {
    const wrapper = mount(Page, {
      attachTo: document.body,
      global: {
        stubs: {
          NuxtLink: { template: '<a><slot /></a>' },
          LuaCodeEditor: { props: ['modelValue'], template: '<textarea data-testid="code" :value="modelValue" />' },
          LuaKpiWizard: true, LuaApiReferencePanel: true, LuaConsoleOutput: true, LuaScheduleEditor: true, LuaRunHistory: true,
          LuaScheduleOverview: true, LuaRunAsNote: true, PageState: true, SkeletonPanes: true
        }
      }
    })
    await flushPromises()
    return wrapper
  }

  it('starts a new script from a template and leaves the selected one alone', async () => {
    const wrapper = await mountPage()
    const setup = (wrapper.vm as any).$.setupState
    expect(setup.selectedScriptId).toBe('s1')
    const templateButton = wrapper.findAll('button').find(b => b.text().includes('Nightly Shift Report'))!
    await templateButton.trigger('click')
    expect(setup.selectedScriptId).toBeNull()
    expect(setup.editorDesc).toBe('')
    expect(setup.statusMessage).toContain('"NV Demo - SLA Risk Report" is unchanged')
    expect(replace).toHaveBeenCalledWith({ query: { script: undefined } })
    await setup.handleSave()
    expect(lua.saveScript.mock.calls.at(-1)![0].id).toBeUndefined()
    wrapper.unmount()
  })

  it('saves the enabled switch and asks in a dialog before deleting', async () => {
    const confirmSpy = vi.fn(() => true)
    vi.stubGlobal('confirm', confirmSpy)
    const wrapper = await mountPage()
    const setup = (wrapper.vm as any).$.setupState
    setup.selectScript(script)
    await flushPromises()
    await wrapper.find('[data-testid="script-enabled"]').setValue(false)
    await setup.handleSave()
    expect(lua.saveScript.mock.calls.at(-1)![0]).toMatchObject({ id: 's1', isActive: false })
    // Every write ends in a toast (round 3 UI review: save and delete had no feedback).
    const { toast } = await import('vue-sonner')
    expect(toast.success).toHaveBeenCalledWith('Script "NV Demo - SLA Risk Report" saved.')

    setup.selectScript(script)
    await flushPromises()
    await wrapper.find('button[aria-label="Delete script"]').trigger('click')
    await flushPromises()
    expect(confirmSpy).not.toHaveBeenCalled()
    expect(lua.deleteScript).not.toHaveBeenCalled()
    expect(document.body.textContent).toContain('Delete script "NV Demo - SLA Risk Report"?')
    document.querySelector<HTMLButtonElement>('[data-testid="confirm-action"]')!.click()
    await flushPromises()
    expect(lua.deleteScript).toHaveBeenCalledWith('s1')
    expect(toast.success).toHaveBeenCalledWith('Script "NV Demo - SLA Risk Report" deleted.')
    wrapper.unmount()
  })
})
