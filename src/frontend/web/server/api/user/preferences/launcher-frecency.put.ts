import { defineEventHandler, readBody, createError } from 'h3'
import { requireSelf } from '../../../utils/authz'
import { writeUserPreference } from '../../../utils/userPreferencesStore'
import { normalizeFrecencyEntries } from '../../../../app/utils/launcher/frecency'

/**
 * Replaces the signed-in user's launcher frecency (`{ entries }`). Entries are validated and capped
 * (`normalizeFrecencyEntries`: in-app routes only, bounded size), own account only.
 */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => null)
  const { id } = await requireSelf(event, body?.userId, 'Launcher history')
  if (!body || !Array.isArray(body.entries)) throw createError({ statusCode: 400, statusMessage: 'entries (array) is required.' })
  const entries = normalizeFrecencyEntries(body.entries)
  try {
    await writeUserPreference(id, 'launcher-frecency', entries)
  } catch {
    throw createError({ statusCode: 503, statusMessage: 'Preferences are unavailable (database).' })
  }
  return { entries }
})
