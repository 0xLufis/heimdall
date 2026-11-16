import { computed, ref, type ComputedRef } from 'vue'
import type { LuaAccessRequest, LuaAccessRequestStatus, LuaAccessRight } from '~/types/lua'
import { getMaintenanceService } from '~/services/maintenance'

const BASE = '/api/v1/lua'
const requestPath = (id: string) => `${BASE}/access-requests/${encodeURIComponent(id)}`

/**
 * Access requests and grants of Lua scripts (`LuaAccessRequestController` through the BFF's
 * `/api/v1/lua` proxy). Calls throw on failure; read the backend's reason with `fetchErrorMessage`.
 */
export function useLuaAccess() {
  /**
   * The rights a script can be granted, with the policy each stands for. With `scriptId` each right
   * also says whether that script's run-as user already holds it (`alreadyHeld`); the backend then
   * answers 403 / 404 as it would for reading the script.
   */
  const listRights = (scriptId?: string | null) =>
    $fetch<LuaAccessRight[]>(`${BASE}/access-rights`, scriptId ? { query: { scriptId } } : undefined)

  /** The requests and grants of one script. */
  const listForScript = (scriptId: string, status?: LuaAccessRequestStatus) =>
    $fetch<LuaAccessRequest[]>(`${BASE}/scripts/${encodeURIComponent(scriptId)}/access-requests`, { query: status ? { status } : undefined })

  /** `mine`: filed by the caller; `approvals`: pending ones the caller may decide; `all`: the caller's organisation scope. */
  const list = (view: 'mine' | 'approvals' | 'all', status?: LuaAccessRequestStatus) =>
    $fetch<LuaAccessRequest[]>(`${BASE}/access-requests`, { query: { view, ...(status ? { status } : {}) } })

  const file = (scriptId: string, body: { right: string; reason: string }) =>
    $fetch<LuaAccessRequest>(`${BASE}/scripts/${encodeURIComponent(scriptId)}/access-requests`, { method: 'POST', body })

  const approve = (id: string, body: { note?: string; expiresAt?: string | null }) =>
    $fetch<LuaAccessRequest>(`${requestPath(id)}/approve`, { method: 'POST', body })
  const reject = (id: string, body: { note?: string }) =>
    $fetch<LuaAccessRequest>(`${requestPath(id)}/reject`, { method: 'POST', body })
  const revoke = (id: string, body: { note?: string }) =>
    $fetch<LuaAccessRequest>(`${requestPath(id)}/revoke`, { method: 'POST', body })
  const cancel = (id: string) =>
    $fetch<LuaAccessRequest>(`${requestPath(id)}/cancel`, { method: 'POST' })

  /** Calls `handler` for every `LuaAccessRequestChanged` the hub delivers; returns the unsubscribe function. */
  const onChanged = (handler: (request: LuaAccessRequest) => void): (() => void) => {
    if (typeof window === 'undefined') return () => {}
    try {
      return getMaintenanceService().subscribeToEvents((event) => {
        if (event.type === 'LuaAccessRequestChanged' && event.luaAccessRequest) handler(event.luaAccessRequest)
      })
    } catch {
      return () => {}
    }
  }

  return { listRights, listForScript, list, file, approve, reject, revoke, cancel, onChanged }
}

interface ApprovalCountState { count: number; loaded: boolean; subscribed: boolean }
const fallbackCount = ref<ApprovalCountState>({ count: 0, loaded: false, subscribed: false })

/**
 * How many Lua access requests wait for the viewer's decision, shared by the sidebar entry and the
 * scripts pages. Loaded once per app in the browser and again whenever the hub reports a change
 * (`LuaAccessRequestChanged`); stays 0 when the request fails (a role that may not list them).
 */
export function useLuaApprovalCount(): { count: ComputedRef<number>; refresh: () => Promise<void>; ensureLoaded: () => void } {
  const state = typeof useState !== 'undefined'
    ? useState<ApprovalCountState>('lua_access_approvals', () => ({ count: 0, loaded: false, subscribed: false }))
    : fallbackCount

  async function refresh() {
    if (typeof window === 'undefined' || typeof $fetch === 'undefined') return
    try {
      const pending = await $fetch<LuaAccessRequest[]>(`${BASE}/access-requests`, { query: { view: 'approvals' } })
      state.value = { ...state.value, count: Array.isArray(pending) ? pending.length : 0, loaded: true }
    } catch {
      state.value = { ...state.value, count: 0, loaded: true }
    }
  }

  function ensureLoaded() {
    if (typeof window === 'undefined') return
    if (!state.value.subscribed) {
      state.value = { ...state.value, subscribed: true }
      try {
        getMaintenanceService().subscribeToEvents((event) => {
          if (event.type === 'LuaAccessRequestChanged') void refresh()
        })
      } catch {
        // No hub (tests, offline): the count is refreshed by the pages that change it.
      }
    }
    if (!state.value.loaded) void refresh()
  }

  return { count: computed(() => state.value.count), refresh, ensureLoaded }
}
