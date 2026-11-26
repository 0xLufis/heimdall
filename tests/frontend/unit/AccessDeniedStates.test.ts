import { describe, it, expect, vi, afterEach } from 'vitest'
import { flushPromises, mount } from '@vue/test-utils'
import { nextTick, ref } from 'vue'
import { isAccessRefused, pageLoadFailure } from '~/utils/fetchError'
import ReadOnlyNotice from '~/components/common/ReadOnlyNotice.vue'
import { RBAC_TOOLTIPS } from '~/composables/useRbacPermission'

/**
 * One access-denied pattern (UI review r8, B1-B5): a page whose data the API refused shows `PageState kind="forbidden"`
 * with a sentence naming who may use it, never a bare "Forbidden" or editable defaults; content that may be read but
 * not changed carries `ReadOnlyNotice` and locked controls.
 */
describe('page load failures', () => {
  it('reads 401 / 403 as no access and anything else as an error', () => {
    expect(isAccessRefused({ statusCode: 403 })).toBe(true)
    expect(isAccessRefused({ response: { status: 401 } })).toBe(true)
    expect(isAccessRefused({ statusCode: 404 })).toBe(false)
    expect(isAccessRefused(new Error('offline'))).toBe(false)
    const texts = { forbidden: 'Scripts need an engineering role.', fallback: 'Could not load the scripts.' }
    expect(pageLoadFailure({ statusCode: 403, statusMessage: 'Forbidden' }, texts)).toEqual({ kind: 'forbidden', message: 'Scripts need an engineering role.' })
    expect(pageLoadFailure({ statusCode: 502, data: { statusMessage: 'Backend unavailable' } }, texts)).toEqual({ kind: 'error', message: 'Backend unavailable' })
    expect(pageLoadFailure({}, texts)).toEqual({ kind: 'error', message: 'Could not load the scripts.' })
  })

  it('names the roles of the backend policy, not a sentence about one role', () => {
    expect(RBAC_TOOLTIPS.LUA_SCRIPTS).toMatch(/^Requires one of these roles to read and run Lua scripts: System Administrator, /)
    expect(RBAC_TOOLTIPS.PLUGIN_MANAGEMENT).toMatch(/^Requires one of these roles to register and push agent plugins: /)
    expect(RBAC_TOOLTIPS.PLUGIN_MANAGEMENT).not.toMatch(/Plant Director/)
  })

  it('the read-only notice says why editing is locked', () => {
    const wrapper = mount(ReadOnlyNotice, { props: { message: RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT } })
    expect(wrapper.attributes('role')).toBe('note')
    expect(wrapper.text()).toBe(`Read only. ${RBAC_TOOLTIPS.ENDPOINT_MANAGEMENT}`)
  })
})

describe('the script list when it is refused', () => {
  afterEach(() => { vi.unstubAllGlobals() })

  it('flags the refusal for the page, and clears it once the list loads', async () => {
    vi.stubGlobal('$fetch', vi.fn(async (url: string) => {
      if (url === '/api/v1/lua/scripts') throw Object.assign(new Error('Forbidden'), { statusCode: 403, statusMessage: 'Forbidden' })
      return []
    }))
    const { useLuaExtensions } = await import('~/composables/useLuaExtensions')
    const lua = useLuaExtensions()
    await lua.fetchScripts()
    expect(lua.listRefused.value).toBe(true)
    vi.stubGlobal('$fetch', vi.fn(async () => []))
    await lua.fetchScripts()
    expect(lua.listRefused.value).toBe(false)
  })
})

describe('the automation API keys panel', () => {
  afterEach(() => { vi.unstubAllGlobals() })

  it('does not request keys for a role that may not manage them, and loads once it may', { timeout: 30000 }, async () => {
    const fetchMock = vi.fn(async () => [])
    vi.stubGlobal('$fetch', fetchMock)
    const { default: Panel } = await import('~/components/admin/AutomationApiKeysPanel.vue')
    const canManage = ref(false)
    const wrapper = mount(Panel, { props: { canManage: canManage.value, error: '', successMsg: '' } })
    await flushPromises()
    expect(fetchMock).not.toHaveBeenCalled()
    await wrapper.setProps({ canManage: true })
    await nextTick()
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledTimes(1)
    await wrapper.setProps({ canManage: false })
    await wrapper.setProps({ canManage: true })
    await flushPromises()
    expect(fetchMock).toHaveBeenCalledTimes(1)
  })
})
