/**
 * Sorting and grouping behind `components/common/DataTable.vue` (Vue-free, unit-tested).
 */
export interface TableSort {
  key: string
  dir: 'asc' | 'desc'
}

const isBlank = (value: unknown) =>
  value === null || value === undefined || value === '' || (typeof value === 'number' && Number.isNaN(value))

const collator = new Intl.Collator(undefined, { numeric: true, sensitivity: 'base' })

/** Numbers numerically, dates by time, booleans false-first, everything else as numeric-aware text. */
export function compareValues(a: unknown, b: unknown): number {
  if (typeof a === 'number' && typeof b === 'number') return a - b
  if (a instanceof Date && b instanceof Date) return a.getTime() - b.getTime()
  if (typeof a === 'boolean' && typeof b === 'boolean') return Number(a) - Number(b)
  return collator.compare(String(a), String(b))
}

/** A sorted copy; rows without a value go last in either direction, ties keep their order. */
export function sortRows<R>(rows: readonly R[], sort: TableSort, valueOf: (row: R) => unknown): R[] {
  const factor = sort.dir === 'desc' ? -1 : 1
  return rows
    .map((row, index) => ({ row, index, value: valueOf(row) }))
    .sort((x, y) => {
      const blankX = isBlank(x.value)
      const blankY = isBlank(y.value)
      if (blankX || blankY) return blankX === blankY ? x.index - y.index : blankX ? 1 : -1
      return factor * compareValues(x.value, y.value) || x.index - y.index
    })
    .map(entry => entry.row)
}

export interface RowGroup<R> {
  label: string
  rows: R[]
}

/** Rows under their group label (row order kept inside a group); unlabelled rows go last under `fallback`. */
export function groupRows<R>(
  rows: readonly R[],
  labelOf: (row: R) => string | null | undefined,
  order: (a: string, b: string) => number = compareValues,
  fallback = 'Unassigned'
): RowGroup<R>[] {
  const groups = new Map<string, R[]>()
  for (const row of rows) {
    const label = (labelOf(row) || '').trim() || fallback
    const bucket = groups.get(label)
    if (bucket) bucket.push(row)
    else groups.set(label, [row])
  }
  return [...groups.entries()]
    .sort(([a], [b]) => (a === fallback ? 1 : b === fallback ? -1 : order(a, b)))
    .map(([label, groupedRows]) => ({ label, rows: groupedRows }))
}
