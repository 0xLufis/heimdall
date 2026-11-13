import { createError, defineEventHandler, readBody } from 'h3'
import { setOuGovernance } from '../../../utils/activeDirectoryStore'
import { requirePolicy } from '../../../utils/authz'

const ACCESS_LEVELS = ['read_only', 'read_write', 'unapproved'] as const

/**
 * Approves (or revokes) an AD OU for host ingestion. IT administrators only; the approver is the
 * signed-in caller - never a name from the body, and no account is provisioned for it.
 */
export default defineEventHandler(async (event) => {
  const caller = await requirePolicy(event, 'ItAdministration')
  const body = await readBody(event).catch(() => null)
  if (!body || typeof body.ouPath !== 'string' || !body.ouPath.trim()) {
    throw createError({ statusCode: 400, statusMessage: 'OU path must be specified.' })
  }
  const accessLevel = (ACCESS_LEVELS as readonly string[]).includes(body.accessLevel) ? body.accessLevel : 'read_write'
  const notes = typeof body.notes === 'string' ? body.notes : undefined

  const record = setOuGovernance(body.ouPath, accessLevel, caller.id, notes)
  return {
    success: true,
    governance: record,
    message: `OU '${body.ouPath}' governance updated to '${accessLevel}'.`
  }
})
