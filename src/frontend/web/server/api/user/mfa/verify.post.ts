import { defineEventHandler, readBody, createError } from 'h3'
import { verifyAndEnableMfa } from '../../../utils/userMfaStore'
import { requireMfaCaller, rethrowMfaError } from '../../../utils/mfaCaller'
import { withMfaAttemptLimit } from '../../../utils/mfaAttemptGuard'

/** Confirms a pending enrollment with the first TOTP code; wrong codes are rate limited (429). */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  const code = body?.code
  if (!code || typeof code !== 'string') {
    throw createError({ statusCode: 400, message: 'Verification code is required.' })
  }
  try {
    return await withMfaAttemptLimit(event, user.id, () => verifyAndEnableMfa(user.id, code))
  } catch (err) {
    rethrowMfaError(err)
  }
})
