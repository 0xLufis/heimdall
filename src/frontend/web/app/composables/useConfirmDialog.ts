import { computed, ref } from 'vue'

export interface ConfirmDialogOptions {
  title: string
  description?: string
  confirmLabel?: string
  /** "destructive" (red confirm: delete, remove) is the default; "default" for a change that destroys nothing. */
  variant?: 'destructive' | 'default'
}

/**
 * An awaitable in-app confirmation, for code that used the browser's `confirm()` in the middle of a function or a
 * route guard: `if (!(await confirmDialog.ask({ title: 'Delete …?' }))) return`. The component renders one
 * `ConfirmActionDialog` bound to it:
 *
 *   <ConfirmActionDialog v-bind="confirmDialog.props.value" @confirm="confirmDialog.confirm" @update:open="confirmDialog.setOpen" />
 *
 * Closing the dialog (Cancel, Escape, outside click) answers false; asking again while a question is open answers
 * the open one false first.
 */
export function useConfirmDialog() {
  const open = ref(false)
  const options = ref<ConfirmDialogOptions>({ title: '' })
  let answer: ((value: boolean) => void) | null = null

  function settle(value: boolean) {
    open.value = false
    const resolve = answer
    answer = null
    resolve?.(value)
  }

  function ask(next: ConfirmDialogOptions): Promise<boolean> {
    if (answer) settle(false)
    options.value = next
    open.value = true
    return new Promise<boolean>((resolve) => { answer = resolve })
  }

  const props = computed(() => ({
    open: open.value,
    title: options.value.title,
    description: options.value.description ?? '',
    confirmLabel: options.value.confirmLabel ?? 'Confirm',
    confirmVariant: options.value.variant ?? 'destructive'
  }))

  return {
    ask,
    props,
    confirm: () => settle(true),
    setOpen: (value: boolean) => { if (!value) settle(false) }
  }
}
