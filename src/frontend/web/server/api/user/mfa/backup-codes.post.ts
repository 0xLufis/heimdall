import { defineEventHandler, readBody } from 'h3'
import { getBackupCodesRemaining, regenerateBackupCodes } from '../../../utils/userMfaStore'
import { requireMfaCaller, rethrowMfaError } from '../../../utils/mfaCaller'

/**
 * `action: 'regenerate'` issues new backup codes and returns them - the only time they are shown.
 * Any other action reports how many unused codes remain: stored codes are digests and cannot be
 * shown again.
 */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  try {
    if (body?.action === 'regenerate') {
      const codes = await regenerateBackupCodes(user.id)
      return { success: true, backupCodes: codes, backupCodesRemaining: codes.length }
    }
    return { success: true, backupCodes: [], backupCodesRemaining: await getBackupCodesRemaining(user.id) }
  } catch (err) {
    rethrowMfaError(err)
  }
})
