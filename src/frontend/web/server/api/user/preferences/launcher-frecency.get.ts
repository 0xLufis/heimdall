import { defineEventHandler, createError } from 'h3'
import { requireUser } from '../../../utils/authz'
import { readUserPreference } from '../../../utils/userPreferencesStore'
import { normalizeFrecencyEntries } from '../../../../app/utils/launcher/frecency'

/** The signed-in user's launcher frecency (recently and often picked results); own account only. */
export default defineEventHandler(async (event) => {
  const { id } = await requireUser(event)
  try {
    return { entries: normalizeFrecencyEntries(await readUserPreference(id, 'launcher-frecency')) }
  } catch {
    throw createError({ statusCode: 503, statusMessage: 'Preferences are unavailable (database).' })
  }
})
