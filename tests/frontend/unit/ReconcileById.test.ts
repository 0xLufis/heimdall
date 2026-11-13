import { describe, it, expect } from 'vitest'
import { reactive, effect } from 'vue'
import { reconcileById } from '../../../src/frontend/web/app/utils/reconcileById'

describe('reconcileById', () => {
  it('returns the current array untouched when nothing changed', () => {
    const current = [{ id: 'a', n: 1, tags: ['x'] }, { id: 'b', n: 2, tags: [] }]
    const next = [{ id: 'a', n: 1, tags: ['x'] }, { id: 'b', n: 2, tags: [] }]
    expect(reconcileById(current, next)).toBe(current)
  })

  it('keeps the existing objects and writes only the changed fields', () => {
    const a = { id: 'a', n: 1, telemetry: { cpu: 10 }, gone: true } as Record<string, unknown>
    const b = { id: 'b', n: 2, telemetry: { cpu: 20 } }
    const current = [a, b]
    const result = reconcileById(current, [{ id: 'a', n: 5, telemetry: { cpu: 10 } }, { id: 'b', n: 2, telemetry: { cpu: 25 } }])
    expect(result).toBe(current)
    expect(result[0]).toBe(a)
    expect(a.n).toBe(5)
    expect('gone' in a).toBe(false)
    expect(b.telemetry).toEqual({ cpu: 25 })
  })

  it('follows additions, removals and reordering with a new array, reusing kept objects', () => {
    const a = { id: 'a', n: 1 }
    const b = { id: 'b', n: 2 }
    const result = reconcileById([a, b], [{ id: 'c', n: 3 }, { id: 'a', n: 1 }])
    expect(result).toHaveLength(2)
    expect(result[0]).toEqual({ id: 'c', n: 3 })
    expect(result[1]).toBe(a)
  })

  it('compares dates by time and treats items without an id as new', () => {
    const when = new Date(1000)
    const a = { id: 'a', at: when }
    reconcileById([a], [{ id: 'a', at: new Date(1000) }])
    expect(a.at).toBe(when)
    const anon = { id: undefined, n: 1 }
    const result = reconcileById([{ id: undefined, n: 1 }], [anon])
    expect(result[0]).toBe(anon)
  })

  it('re-runs only the effects of the rows that changed', () => {
    const list = reactive([{ id: 'a', n: 1 }, { id: 'b', n: 2 }, { id: 'c', n: 3 }])
    const runs: Record<string, number> = { a: 0, b: 0, c: 0 }
    for (const item of list) effect(() => { void item.n; runs[item.id]!++ })
    const listRuns = { count: 0 }
    effect(() => { void list.length; listRuns.count++ })

    const result = reconcileById(list, [{ id: 'a', n: 1 }, { id: 'b', n: 20 }, { id: 'c', n: 3 }])
    expect(result).toBe(list)
    expect(runs).toEqual({ a: 1, b: 2, c: 1 })
    expect(listRuns.count).toBe(1)
  })
})
