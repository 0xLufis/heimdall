import { nextTick, watch, type Ref } from 'vue'

/** Elements that take keyboard focus inside a dialog. */
const FOCUSABLE_SELECTOR = [
  'a[href]', 'button:not([disabled])', 'input:not([disabled]):not([type="hidden"])', 'select:not([disabled])',
  'textarea:not([disabled])', '[tabindex]:not([tabindex="-1"])', '[contenteditable="true"]'
].join(',')

/** Visible, focusable descendants of `container`, in tab order. */
export function focusableElements(container: HTMLElement): HTMLElement[] {
  return Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR))
    .filter(el => !el.hasAttribute('inert') && el.getAttribute('aria-hidden') !== 'true')
}

/**
 * Modal keyboard behaviour for a hand-built dialog panel (one that is not a reka-ui Dialog):
 * focus moves into the panel when it opens and back to the opener when it closes, Tab / Shift+Tab
 * cycle inside it, and Escape closes it. Bind the returned `onKeydown` to the panel element.
 * Nested dialogs teleported to <body> keep their own handling: their key events never reach the panel.
 */
export function useDialogFocusTrap(container: Ref<HTMLElement | null>, isOpen: () => boolean, close: () => void) {
  let returnFocusTo: HTMLElement | null = null

  watch(isOpen, async (open) => {
    if (typeof document === 'undefined') return
    if (open) {
      returnFocusTo = document.activeElement instanceof HTMLElement ? document.activeElement : null
      await nextTick()
      const panel = container.value
      if (!panel) return
      const first = panel.querySelector<HTMLElement>('[data-autofocus]') ?? focusableElements(panel)[0] ?? panel
      first.focus({ preventScroll: true })
    } else if (returnFocusTo && document.contains(returnFocusTo)) {
      returnFocusTo.focus({ preventScroll: true })
      returnFocusTo = null
    }
  }, { immediate: true })

  function onKeydown(event: KeyboardEvent) {
    const panel = container.value
    if (!panel || event.defaultPrevented) return
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      close()
      return
    }
    if (event.key !== 'Tab') return
    const items = focusableElements(panel)
    if (items.length === 0) {
      event.preventDefault()
      panel.focus({ preventScroll: true })
      return
    }
    const first = items[0]!
    const last = items[items.length - 1]!
    const active = document.activeElement
    if (event.shiftKey && (active === first || active === panel)) {
      event.preventDefault()
      last.focus()
    } else if (!event.shiftKey && active === last) {
      event.preventDefault()
      first.focus()
    }
  }

  return { onKeydown }
}
