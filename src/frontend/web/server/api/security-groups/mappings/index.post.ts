import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { backendFetch } from '../../../utils/backendFetch'
import { toMappingWriteDto } from '../../../utils/securityGroupBackend'

export default defineEventHandler(async (event) => {
  // Mapping a directory group to a role grants that role, so only IT administrators may do it; the
  // backend additionally refuses platform-administration roles unless the caller is a platform admin.
  const caller = await requirePolicy(event, 'ItAdministration')
  const dto = toMappingWriteDto(await readBody(event))
  if (!dto.groupIdentifier || !dto.displayName || !dto.mappedRole) {
    throw createError({ statusCode: 400, statusMessage: 'groupIdentifier, displayName, and mappedRole are required.' })
  }
  // The audit trail names the signed-in administrator; it is never taken from the request body.
  return backendFetch(event, 'SecurityGroupMapping', {
    method: 'POST',
    body: {
      ...dto,
      sourceSystem: dto.sourceSystem ?? 'Heimdall Web UI',
      requestedBy: caller.email || caller.id,
      approvedBy: caller.email || caller.id
    }
  })
})
