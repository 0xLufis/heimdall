import { defineEventHandler, readBody, createError } from 'h3'
import { requireSelf } from '../../../utils/authz'
import { writeUserPreference } from '../../../utils/userPreferencesStore'
import { normalizeBubblePresets } from '../../../../app/utils/telemetryBubblePresets'

/** Replaces the signed-in user's telemetry bubble presets (`{ presets }`, validated; own account only). */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => null)
  const { id } = await requireSelf(event, body?.userId, 'Telemetry bubble presets')
  if (!body || !Array.isArray(body.presets)) throw createError({ statusCode: 400, statusMessage: 'presets (array) is required.' })
  const presets = normalizeBubblePresets(body.presets)
  try {
    await writeUserPreference(id, 'telemetry-bubble-presets', presets)
  } catch {
    throw createError({ statusCode: 503, statusMessage: 'Preferences are unavailable (database).' })
  }
  return { presets }
})
