import { defineEventHandler, readBody, createError } from 'h3'
import { verifyMfaChallenge } from '../../../utils/userMfaStore'
import { requireMfaCaller } from '../../../utils/mfaCaller'

export default defineEventHandler(async (event) => {
  const body = await readBody(event).catch(() => ({}))
  const user = await requireMfaCaller(event, body?.userId)
  const code = body?.code
  if (!code || typeof code !== 'string') {
    throw createError({ statusCode: 400, message: 'Authentication code is required.' })
  }
  try {
    return verifyMfaChallenge(user.id, code)
  } catch (err: any) {
    throw createError({ statusCode: 400, message: err.message || 'Challenge failed.' })
  }
})
