import { defineEventHandler, readBody, createError } from 'h3'
import { backendFetch } from '../../utils/backendFetch'

/** Dedicates a personnel group (`targetType: 'group'`) or technician (`'person'`) to a machine group. */
export default defineEventHandler(async (event) => {
  const body = await readBody(event)
  if (!body?.machineGroupId || !body?.targetId) {
    throw createError({ statusCode: 400, statusMessage: 'machineGroupId and targetId are required.' })
  }
  return backendFetch(event, 'delegation/dedications/machine-group', {
    method: 'POST',
    body: {
      machineGroupId: String(body.machineGroupId),
      targetType: body.targetType === 'person' ? 'person' : 'group',
      targetId: String(body.targetId),
      targetName: body.targetName ? String(body.targetName) : null
    }
  })
})
