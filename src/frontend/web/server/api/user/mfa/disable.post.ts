import { defineEventHandler, readBody } from 'h3'
import { disableUserMfa } from '../../../utils/userMfaStore'
import { requireMfaCaller } from '../../../utils/mfaCaller'

export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  return disableUserMfa(user.id)
})
