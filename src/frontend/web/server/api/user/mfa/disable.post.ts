import { defineEventHandler, readBody, createError } from 'h3'
import { disableUserMfa, getUserMfaState, verifyMfaChallenge } from '../../../utils/userMfaStore'
import { requireMfaCaller, rethrowMfaError } from '../../../utils/mfaCaller'
import { withMfaAttemptLimit } from '../../../utils/mfaAttemptGuard'

/**
 * Turns MFA off for the caller. With MFA enabled this needs a current TOTP or an unused backup code
 * (`code`), checked under the same failed-attempt limits as a challenge: a hijacked session alone
 * must not be able to remove the second factor. An unfinished enrollment is discarded without one.
 */
export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  const state = await getUserMfaState(user.id)
  if (state.enabled) {
    const code = body?.code
    if (!code || typeof code !== 'string') {
      throw createError({ statusCode: 400, message: 'An authentication or backup code is required to disable MFA.' })
    }
    try {
      await withMfaAttemptLimit(event, user.id, () => verifyMfaChallenge(user.id, code))
    } catch (err) {
      rethrowMfaError(err)
    }
  }
  return disableUserMfa(user.id)
})
