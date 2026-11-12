import { defineEventHandler, readBody, createError } from 'h3'
import { regenerateBackupCodes, getBackupCodes } from '../../../utils/userMfaStore'
import { requireMfaCaller } from '../../../utils/mfaCaller'

export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  const action = body?.action || 'get'
  try {
    if (action === 'regenerate') {
      const codes = regenerateBackupCodes(user.id)
      return { success: true, backupCodes: codes }
    }
    const codes = getBackupCodes(user.id)
    return { success: true, backupCodes: codes }
  } catch (err: any) {
    throw createError({ statusCode: 400, message: err.message || 'Failed to manage backup codes.' })
  }
})
