/**
 * Catalog of the plant CAD (DXF) floor plans the map and client views can display.
 */

/** A selectable DXF floor plan. */
export interface FloorPlanOption {
  id: string
  name: string
  /** Public URL of the DXF drawing. */
  url: string
  badge: string
}

/** Plan shown by default and whenever a requested plan id is unknown. */
export const DEFAULT_FLOOR_PLAN: FloorPlanOption = {
  id: 'production_hall',
  name: 'Master Production Hall',
  url: '/sample/production_hall.dxf',
  badge: 'Integrated Hall'
}

/** All selectable plans, default first. */
export const AVAILABLE_FLOOR_PLANS: readonly FloorPlanOption[] = [
  DEFAULT_FLOOR_PLAN,
  { id: 'line_a', name: 'Line A - Pre-Assembly', url: '/sample/LINE-A.dxf', badge: 'Cell Line' },
  { id: 'line_b', name: 'Line B - Screwing & Fastening', url: '/sample/LINE-B.dxf', badge: 'Cell Line' },
  { id: 'line_c', name: 'Line C - Vision & Quality', url: '/sample/LINE-C.dxf', badge: 'Cell Line' },
  { id: 'line_d', name: 'Line D - Dispensing & Bonding', url: '/sample/LINE-D.dxf', badge: 'Cell Line' },
  { id: 'line_e', name: 'Line E - Robotic Welding', url: '/sample/LINE-E.dxf', badge: 'Cell Line' },
  { id: 'line_f', name: 'Line F - Mechanical Assembly', url: '/sample/LINE-F.dxf', badge: 'Cell Line' },
  { id: 'line_g', name: 'Line G - High Voltage Battery', url: '/sample/LINE-G.dxf', badge: 'Cell Line' },
  { id: 'line_h', name: 'Line H - Powertrain Cells', url: '/sample/LINE-H.dxf', badge: 'Cell Line' },
  { id: 'line_i', name: 'Line I - Subassembly Line', url: '/sample/LINE-I.dxf', badge: 'Cell Line' },
  { id: 'line_j', name: 'Line J - EOL Final Testing', url: '/sample/LINE-J.dxf', badge: 'Cell Line' },
  { id: 'assembly_line', name: 'Assembly Line Overview', url: '/sample/assembly_line.dxf', badge: 'Overview' }
]

/** Resolves a plan by id, falling back to {@link DEFAULT_FLOOR_PLAN}. */
export function resolveFloorPlan(id: string): FloorPlanOption {
  return AVAILABLE_FLOOR_PLANS.find(p => p.id === id) ?? DEFAULT_FLOOR_PLAN
}
