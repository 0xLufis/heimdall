import { defineEventHandler, readBody } from 'h3'
import { initiateMfaSetup } from '../../../utils/userMfaStore'
import { requireMfaCaller } from '../../../utils/mfaCaller'

export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  // The account label in the authenticator app is the session's e-mail, not a client value.
  return initiateMfaSetup(user.id, user.email || user.id)
})
