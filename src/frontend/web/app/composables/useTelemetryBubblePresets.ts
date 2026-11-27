import { computed, ref } from 'vue'
import {
  BUILT_IN_BUBBLE_PRESETS,
  MAX_USER_BUBBLE_PRESETS,
  matchingPresetId,
  normalizeBubblePresets,
  presetIdFor,
  type BubbleFields,
  type BubblePreset
} from '~/utils/telemetryBubblePresets'
import { asFetchError } from '~/utils/fetchError'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

const PRESETS_URL = '/api/user/preferences/telemetry-bubble-presets'

/**
 * The plant map's telemetry bubble presets: built-ins plus the signed-in user's own, saved per user
 * by the BFF. `fields` is the current selection the map renders.
 */
export function useTelemetryBubblePresets(initial: BubbleFields = { ...BUILT_IN_BUBBLE_PRESETS[0]!.fields }) {
  const fields = ref<BubbleFields>({ ...initial })
  const userPresets = ref<BubblePreset[]>([])
  const error = ref('')
  const saving = ref(false)

  const presets = computed<BubblePreset[]>(() => [...BUILT_IN_BUBBLE_PRESETS, ...userPresets.value])
  const activePresetId = computed(() => matchingPresetId(fields.value, presets.value))
  const canSaveMore = computed(() => userPresets.value.length < MAX_USER_BUBBLE_PRESETS)

  const load = async () => {
    try {
      const res = await $fetch<{ presets?: unknown }>(PRESETS_URL)
      userPresets.value = normalizeBubblePresets(res?.presets)
    } catch {
      // Not signed in or no database: only the built-ins.
      userPresets.value = []
    }
  }

  const persist = async (next: BubblePreset[]) => {
    saving.value = true
    error.value = ''
    try {
      const res = await $fetch<{ presets?: unknown }>(PRESETS_URL, { method: 'PUT', body: { presets: next } })
      userPresets.value = normalizeBubblePresets(res?.presets)
      return true
    } catch (caught) {
      const err = asFetchError(caught)
      error.value = err?.data?.message || err?.statusMessage || translate(currentAppLocale(), 'map.presets.saveFailed')
      return false
    } finally {
      saving.value = false
    }
  }

  const applyPreset = (id: string) => {
    const preset = presets.value.find(p => p.id === id)
    if (preset) fields.value = { ...preset.fields }
  }

  const toggleField = (key: keyof BubbleFields) => {
    fields.value = { ...fields.value, [key]: !fields.value[key] }
  }

  /** Saves the current selection under `name` (replacing a user preset of the same name). */
  const saveCurrentAs = async (name: string) => {
    const trimmed = name.trim()
    if (!trimmed) return false
    const existing = userPresets.value.find(p => p.name.toLowerCase() === trimmed.toLowerCase())
    const preset: BubblePreset = { id: existing?.id ?? presetIdFor(trimmed, presets.value), name: trimmed, fields: { ...fields.value } }
    const next = existing ? userPresets.value.map(p => (p.id === existing.id ? preset : p)) : [...userPresets.value, preset]
    return persist(next)
  }

  const deletePreset = (id: string) => persist(userPresets.value.filter(p => p.id !== id))

  return { fields, presets, userPresets, activePresetId, canSaveMore, error, saving, load, applyPreset, toggleField, saveCurrentAs, deletePreset }
}
