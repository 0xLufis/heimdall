/**
 * Which readings a station telemetry bubble on the plant map shows, as named presets. Built-in
 * presets ship with the app; users save their own, stored per user by the BFF
 * (`/api/user/preferences/telemetry-bubble-presets`, table `auth.user_preference`).
 */

export interface BubbleFields {
  oee: boolean
  yield: boolean
  partsHour: boolean
  sla: boolean
  oscillation: boolean
}

export interface BubblePreset {
  id: string
  name: string
  fields: BubbleFields
  /** Shipped with the app; cannot be changed or deleted. */
  builtIn?: true
}

export const BUBBLE_FIELD_KEYS = ['oee', 'yield', 'partsHour', 'sla', 'oscillation'] as const
export const BUBBLE_FIELD_LABELS: Record<keyof BubbleFields, string> = {
  oee: 'OEE', yield: 'Yield', partsHour: 'Parts / h', sla: 'SLA', oscillation: 'Dynamics'
}
export const MAX_USER_BUBBLE_PRESETS = 20
export const MAX_PRESET_NAME_LENGTH = 60

const ALL: BubbleFields = { oee: true, yield: true, partsHour: true, sla: true, oscillation: true }

export const BUILT_IN_BUBBLE_PRESETS: readonly BubblePreset[] = Object.freeze([
  { id: 'builtin-full', name: 'Everything', fields: { ...ALL }, builtIn: true },
  { id: 'builtin-production', name: 'Production', fields: { oee: true, yield: true, partsHour: true, sla: false, oscillation: false }, builtIn: true },
  { id: 'builtin-maintenance', name: 'Maintenance', fields: { oee: true, yield: false, partsHour: false, sla: true, oscillation: true }, builtIn: true }
])

const ID_RE = /^[a-z0-9][a-z0-9-]{0,39}$/

/** A stored or submitted preset list, validated: at most 20, unique ids, trimmed names, boolean fields. */
export function normalizeBubblePresets(raw: unknown): BubblePreset[] {
  if (!Array.isArray(raw)) return []
  const seen = new Set<string>()
  const out: BubblePreset[] = []
  for (const item of raw) {
    if (!item || typeof item !== 'object') continue
    const r = item as Record<string, any>
    const id = typeof r.id === 'string' ? r.id.trim().toLowerCase() : ''
    const name = typeof r.name === 'string' ? r.name.trim().slice(0, MAX_PRESET_NAME_LENGTH) : ''
    if (!ID_RE.test(id) || id.startsWith('builtin-') || !name || seen.has(id)) continue
    const f = r.fields && typeof r.fields === 'object' ? r.fields : {}
    const fields = Object.fromEntries(BUBBLE_FIELD_KEYS.map(k => [k, f[k] === true])) as unknown as BubbleFields
    seen.add(id)
    out.push({ id, name, fields })
    if (out.length >= MAX_USER_BUBBLE_PRESETS) break
  }
  return out
}

/** The preset (built-in first) whose fields equal `fields`, or null for a custom selection. */
export function matchingPresetId(fields: BubbleFields, presets: readonly BubblePreset[]): string | null {
  const hit = presets.find(p => BUBBLE_FIELD_KEYS.every(k => p.fields[k] === fields[k]))
  return hit?.id ?? null
}

/** A new preset id from its name (`my-view`, `my-view-2`, ...). */
export function presetIdFor(name: string, existing: readonly BubblePreset[]): string {
  const base = name.toLowerCase().normalize('NFKD').replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '').slice(0, 32) || 'preset'
  const ids = new Set(existing.map(p => p.id))
  let id = base
  for (let n = 2; ids.has(id) || id.startsWith('builtin-'); n++) id = `${base}-${n}`.slice(0, 40)
  return id
}
