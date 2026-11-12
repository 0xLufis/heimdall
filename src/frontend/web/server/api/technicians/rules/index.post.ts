import { defineEventHandler, readBody, createError, setResponseStatus } from 'h3'
import { backendFetch } from '../../../utils/backendFetch'
import { requireUser } from '../../../utils/authz'
import {
  CLIENT_CALLER_FIELDS,
  dedicationCallerFromUser,
  normalizeScopeType,
  validateDedicationGovernance
} from '../../../utils/technicianRulesStore'

export default defineEventHandler(async (event) => {
  const body = await readBody(event)
  if (!body?.technicianName || !body?.targetId) {
    throw createError({ statusCode: 400, statusMessage: 'technicianName and targetId are required' })
  }

  // Who is dedicating comes from the session, not from callerRole / assignedBy* in the body.
  const user = await requireUser(event)
  const caller = dedicationCallerFromUser(user)
  const check = validateDedicationGovernance({
    callerRole: caller.role,
    callerUserName: caller.userName,
    callerUserId: caller.userId,
    technicianName: String(body.technicianName),
    technicianId: body.technicianId,
    scopeType: normalizeScopeType(body.scopeType)
  })
  if (!check.authorized) {
    throw createError({ statusCode: 403, statusMessage: check.error || 'Unauthorized dedication' })
  }

  // Client-chosen caller fields never reach the backend. `assignedByRole` in particular is not
  // forwarded at all: TechnicianController.CreateRule provisions an unknown technician account with
  // `Role = AssignedByRole`, so any value there (even the caller's own role) would become the new
  // account's role. Without it the backend provisions a technician.
  const forwarded: Record<string, unknown> = { ...body }
  for (const field of CLIENT_CALLER_FIELDS) delete forwarded[field]

  const created = await backendFetch(event, 'technician/rules', { method: 'POST', body: forwarded })
  setResponseStatus(event, 201)
  return created
})
