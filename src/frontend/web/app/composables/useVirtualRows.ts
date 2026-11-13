import { computed, onBeforeUnmount, onMounted, ref, toValue, watch, type MaybeRefOrGetter, type Ref } from 'vue'
import { computeVirtualWindow, sameWindow, type VirtualWindow } from '~/utils/virtualWindow'

export interface UseVirtualRowsOptions {
  /** Element whose top edge is the top of the first row (a `tbody`, a list wrapper). */
  container: Ref<HTMLElement | null | undefined>
  /** Number of rows in the full list. */
  count: MaybeRefOrGetter<number>
  /** Row height used until the rendered rows have been measured. */
  estimateRowHeight: number
  /** Rows rendered beyond each edge of the viewport (default 8). */
  overscan?: number
  /** Rows rendered before the first measurement (first client render; default 30). */
  initialRows?: number
  /** Selector of the rendered rows inside `container`, measured to correct the row height. */
  rowSelector?: string
}

/**
 * Windowed rendering for a list that scrolls with the page or any scrollable ancestor (the scroll
 * listener is a capturing one on `window`, so it sees every scroll container). Only the rows near
 * the viewport are rendered; `range.padTop`/`range.padBottom` are the heights of the spacers that
 * stand in for the others. The row height starts at `estimateRowHeight` and follows the average
 * height of the rendered rows.
 */
export function useVirtualRows(options: UseVirtualRowsOptions) {
  const overscan = options.overscan ?? 8
  const initialRows = options.initialRows ?? 30
  const rowSelector = options.rowSelector ?? '[data-virtual-row]'

  const rowHeight = ref(options.estimateRowHeight)
  const scrollOffset = ref(0)
  const viewportHeight = ref(typeof window === 'undefined' ? 0 : window.innerHeight)
  const measured = ref(false)

  // Returns the previous object while the window is unchanged, so scrolling within the overscan
  // does not re-render the list at all (a computed that returns its previous value triggers nothing).
  const range = computed<VirtualWindow>((previous) => {
    const next = computeVirtualWindow({
      count: toValue(options.count),
      rowHeight: rowHeight.value,
      scrollOffset: scrollOffset.value,
      viewportHeight: viewportHeight.value,
      overscan,
      minRows: measured.value ? 0 : initialRows
    })
    return previous && sameWindow(previous, next) ? previous : next
  })

  const readViewport = () => {
    const el = options.container.value
    if (!el || typeof window === 'undefined') return
    const top = el.getBoundingClientRect().top
    scrollOffset.value = -top
    viewportHeight.value = window.innerHeight
    measured.value = true
  }

  const measureRows = () => {
    const el = options.container.value
    if (!el) return
    const rows = el.querySelectorAll<HTMLElement>(rowSelector)
    if (rows.length === 0) return
    let total = 0
    rows.forEach((row) => { total += row.offsetHeight })
    const average = total / rows.length
    // Ignore sub-pixel noise; a hidden list (display: none) measures 0 and is ignored too.
    if (average > 0 && Math.abs(average - rowHeight.value) > 0.5) rowHeight.value = average
  }

  let frame = 0
  const schedule = () => {
    if (frame || typeof window === 'undefined') return
    frame = window.requestAnimationFrame(() => {
      frame = 0
      readViewport()
    })
  }

  // After every render of a new window (and when the container appears behind a v-if), correct
  // the row height and re-read the position: both can move the window once more, then it is stable.
  watch([range, options.container], () => {
    measureRows()
    schedule()
  }, { flush: 'post' })

  onMounted(() => {
    window.addEventListener('scroll', schedule, { capture: true, passive: true })
    window.addEventListener('resize', schedule, { passive: true })
    schedule()
  })

  onBeforeUnmount(() => {
    window.removeEventListener('scroll', schedule, { capture: true })
    window.removeEventListener('resize', schedule)
    if (frame) window.cancelAnimationFrame(frame)
    frame = 0
  })

  return { range, rowHeight, refresh: schedule }
}
