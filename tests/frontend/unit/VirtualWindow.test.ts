import { describe, it, expect } from 'vitest'
import { computeVirtualWindow, chunkRows, sameWindow } from '../../../src/frontend/web/app/utils/virtualWindow'

const base = { count: 1000, rowHeight: 50, viewportHeight: 500, overscan: 5 }

describe('computeVirtualWindow', () => {
  it('renders nothing for an empty list', () => {
    expect(computeVirtualWindow({ ...base, count: 0, scrollOffset: 0 })).toEqual({ start: 0, end: 0, padTop: 0, padBottom: 0 })
  })

  it('covers the viewport plus the overscan at the top of the list', () => {
    const w = computeVirtualWindow({ ...base, scrollOffset: 0 })
    expect(w).toEqual({ start: 0, end: 15, padTop: 0, padBottom: 985 * 50 })
  })

  it('follows the scroll position, the spacers adding up to the full height', () => {
    const w = computeVirtualWindow({ ...base, scrollOffset: 10_000 })
    // rows 200..209 are visible, 5 more on each side
    expect(w.start).toBe(195)
    expect(w.end).toBe(215)
    expect(w.padTop + (w.end - w.start) * 50 + w.padBottom).toBe(1000 * 50)
  })

  it('includes a partly visible row at either edge', () => {
    const w = computeVirtualWindow({ ...base, overscan: 0, scrollOffset: 125 })
    expect(w.start).toBe(2) // row 2 spans 100..150 and is half visible
    expect(w.end).toBe(13) // row 12 spans 600..650, the viewport ends at 625
  })

  it('clamps at the end of the list', () => {
    const w = computeVirtualWindow({ ...base, scrollOffset: 49_800 })
    expect(w.end).toBe(1000)
    expect(w.padBottom).toBe(0)
    expect(w.start).toBe(991)
  })

  it('keeps a few rows at the near edge while the list is out of view', () => {
    // list starts 2000 px below the viewport's top: viewport 0..500 does not reach it
    expect(computeVirtualWindow({ ...base, scrollOffset: -2000 })).toMatchObject({ start: 0, end: 5 })
    // scrolled far past the end of the list
    expect(computeVirtualWindow({ ...base, scrollOffset: 60_000 })).toMatchObject({ start: 995, end: 1000, padBottom: 0 })
  })

  it('renders a list starting part-way down the viewport from its first row', () => {
    const w = computeVirtualWindow({ ...base, overscan: 0, scrollOffset: -300 })
    expect(w).toMatchObject({ start: 0, end: 4 }) // 200 px of the list are visible
  })

  it('honours minRows before anything is measured', () => {
    const w = computeVirtualWindow({ ...base, viewportHeight: 0, overscan: 0, scrollOffset: 0, minRows: 30 })
    expect(w).toMatchObject({ start: 0, end: 30 })
    expect(computeVirtualWindow({ ...base, count: 10, viewportHeight: 0, overscan: 0, scrollOffset: 0, minRows: 30 }).end).toBe(10)
  })

  it('keeps the window size bounded however long the list is', () => {
    for (const count of [1_000, 10_000, 100_000]) {
      const w = computeVirtualWindow({ ...base, count, scrollOffset: count * 25 })
      expect(w.end - w.start).toBeLessThanOrEqual(21)
    }
  })

  it('tolerates a zero or invalid row height and offset', () => {
    const w = computeVirtualWindow({ ...base, rowHeight: 0, scrollOffset: Number.NaN })
    expect(w.start).toBe(0)
    expect(w.end).toBeGreaterThan(0)
  })
})

describe('chunkRows / sameWindow', () => {
  it('splits into rows of the column count, the last one shorter', () => {
    expect(chunkRows([1, 2, 3, 4, 5], 2)).toEqual([[1, 2], [3, 4], [5]])
    expect(chunkRows([1, 2], 0)).toEqual([[1], [2]])
    expect(chunkRows([], 3)).toEqual([])
  })

  it('compares windows by value', () => {
    expect(sameWindow({ start: 1, end: 2, padTop: 3, padBottom: 4 }, { start: 1, end: 2, padTop: 3, padBottom: 4 })).toBe(true)
    expect(sameWindow({ start: 1, end: 2, padTop: 3, padBottom: 4 }, { start: 1, end: 3, padTop: 3, padBottom: 4 })).toBe(false)
  })
})
