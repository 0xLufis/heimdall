/**
 * Row windowing for long lists that scroll with the page (or any ancestor): only the rows that
 * intersect the viewport, plus an overscan margin on each side, are rendered; two spacers stand in
 * for the rest so the scroll height and the scrollbar stay those of the full list.
 *
 * Rows are treated as equally tall (`rowHeight`, measured from the rendered rows by the caller).
 * Lists here are dense tables and card rows of near-constant height; an estimate that is off by a
 * few pixels only shifts the spacers, never hides a row, because the overscan covers it.
 */
export interface VirtualWindowInput {
  /** Number of rows in the full list. */
  count: number
  /** Height of one row in px (> 0). */
  rowHeight: number
  /**
   * Distance from the list's first row to the top of the visible area, in px. Negative while the
   * list starts below the top of the viewport (it is then partly or not at all scrolled into view).
   */
  scrollOffset: number
  /** Height of the visible area in px. */
  viewportHeight: number
  /** Extra rows rendered above and below the visible ones. */
  overscan: number
  /** Rows rendered at least, from the top, while nothing has been measured (first paint, SSR). */
  minRows?: number
}

export interface VirtualWindow {
  /** First rendered row (inclusive). */
  start: number
  /** Row after the last rendered one (exclusive). */
  end: number
  /** Height of the spacer standing in for rows [0, start). */
  padTop: number
  /** Height of the spacer standing in for rows [end, count). */
  padBottom: number
}

const clamp = (value: number, min: number, max: number) => Math.min(max, Math.max(min, value))

export function computeVirtualWindow(input: VirtualWindowInput): VirtualWindow {
  const count = Math.max(0, Math.floor(input.count))
  if (count === 0) return { start: 0, end: 0, padTop: 0, padBottom: 0 }

  const rowHeight = input.rowHeight > 0 ? input.rowHeight : 1
  const overscan = Math.max(0, Math.floor(input.overscan))
  const viewportHeight = Math.max(0, input.viewportHeight)
  const scrollOffset = Number.isFinite(input.scrollOffset) ? input.scrollOffset : 0

  // Visible slice of the list in list coordinates, clipped to the list.
  const visibleTop = clamp(scrollOffset, 0, count * rowHeight)
  const visibleBottom = clamp(scrollOffset + viewportHeight, 0, count * rowHeight)

  let start = clamp(Math.floor(visibleTop / rowHeight) - overscan, 0, count)
  let end = clamp(Math.ceil(visibleBottom / rowHeight) + overscan, start, count)

  // The list is entirely below or above the viewport: keep a small window at the nearer edge so
  // the first rows are already there when the user scrolls to it.
  if (visibleBottom <= visibleTop) {
    if (scrollOffset + viewportHeight <= 0) {
      start = 0
      end = Math.min(count, overscan)
    } else {
      end = count
      start = Math.max(0, count - overscan)
    }
  }

  const minRows = Math.max(0, Math.floor(input.minRows ?? 0))
  if (end - start < minRows) {
    end = Math.min(count, start + minRows)
    start = Math.max(0, Math.min(start, end - minRows))
  }

  return {
    start,
    end,
    padTop: start * rowHeight,
    padBottom: (count - end) * rowHeight
  }
}

export const sameWindow = (a: VirtualWindow, b: VirtualWindow) =>
  a.start === b.start && a.end === b.end && a.padTop === b.padTop && a.padBottom === b.padBottom

/** Splits a list into rows of `columns` items (the last row may be shorter). */
export function chunkRows<T>(items: readonly T[], columns: number): T[][] {
  const size = Math.max(1, Math.floor(columns))
  const rows: T[][] = []
  for (let i = 0; i < items.length; i += size) rows.push(items.slice(i, i + size))
  return rows
}
