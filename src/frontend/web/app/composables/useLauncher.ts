import { readonly, ref, shallowRef } from 'vue'
import type { LauncherScopeId } from '~/types/launcher'

/**
 * Open state of the global launcher (Ctrl/Cmd+K, `/`, the sidebar entry).
 *
 * The state is declared at module level on purpose: there is one launcher per browser tab and
 * every caller (the dialog in the layout, the sidebar trigger, the overview's search field, page
 * buttons) must see the same flag. It is only ever changed in the browser, so the server render
 * never shares it between requests.
 */

export interface LauncherOpenRequest {
  /** Text to start with. */
  raw: string
  scope: LauncherScopeId | null
  /** Changes on every request, so asking again while open re-applies it. */
  nonce: number
}

const isOpen = ref(false)
const openRequest = shallowRef<LauncherOpenRequest>({ raw: '', scope: null, nonce: 0 })

export function useLauncher() {
  /** Opens the launcher (or refocuses it), optionally with a query and scope. */
  const open = (initial: { raw?: string; scope?: LauncherScopeId | null } = {}) => {
    openRequest.value = { raw: initial.raw ?? '', scope: initial.scope ?? null, nonce: openRequest.value.nonce + 1 }
    isOpen.value = true
  }
  const close = () => {
    isOpen.value = false
  }
  const toggle = () => (isOpen.value ? close() : open())
  const setOpen = (value: boolean) => (value ? open() : close())

  return { isOpen: readonly(isOpen), openRequest: readonly(openRequest), open, close, toggle, setOpen }
}
