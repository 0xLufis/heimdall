import { describe, it, expect } from 'vitest'
import { AVAILABLE_FLOOR_PLANS, DEFAULT_FLOOR_PLAN, resolveFloorPlan } from '~/utils/floorPlans'

describe('Floor plan catalog', () => {
  it('lists the default plan first and has unique ids', () => {
    expect(AVAILABLE_FLOOR_PLANS[0]).toBe(DEFAULT_FLOOR_PLAN)
    const ids = AVAILABLE_FLOOR_PLANS.map(p => p.id)
    expect(new Set(ids).size).toBe(ids.length)
  })

  it('resolves a known plan by id', () => {
    expect(resolveFloorPlan('line_c').url).toBe('/sample/LINE-C.dxf')
  })

  it('falls back to the default plan for an unknown id', () => {
    expect(resolveFloorPlan('no-such-plan')).toBe(DEFAULT_FLOOR_PLAN)
  })
})
