import { defineEventHandler, readBody, createError } from 'h3'
import { verifyMfaChallenge } from '../../../utils/userMfaStore'
import { requireMfaCaller, rethrowMfaError } from '../../../utils/mfaCaller'
import { withMfaAttemptLimit } from '../../../utils/mfaAttemptGuard'

/** Re-verifies the caller with a TOTP or backup code; wrong codes are rate limited (429). */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  const code = body?.code
  if (!code || typeof code !== 'string') {
    throw createError({ statusCode: 400, message: 'Authentication code is required.' })
  }
  try {
    return await withMfaAttemptLimit(event, user.id, () => verifyMfaChallenge(user.id, code))
  } catch (err) {
    rethrowMfaError(err)
  }
})
