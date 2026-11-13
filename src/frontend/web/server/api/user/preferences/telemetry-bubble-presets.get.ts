import { defineEventHandler, createError } from 'h3'
import { requireUser } from '../../../utils/authz'
import { readUserPreference } from '../../../utils/userPreferencesStore'
import { normalizeBubblePresets } from '../../../../app/utils/telemetryBubblePresets'

/** The signed-in user's own telemetry bubble presets (built-ins are added by the client). */
export default defineEventHandler(async (event) => {
  const { id } = await requireUser(event)
  try {
    return { presets: normalizeBubblePresets(await readUserPreference(id, 'telemetry-bubble-presets')) }
  } catch {
    throw createError({ statusCode: 503, statusMessage: 'Preferences are unavailable (database).' })
  }
})
