import { defineEventHandler, readBody } from 'h3'
import { automationBackendFetch, requirePresentedAutomationKey, toMappingWriteDto } from '../../../../utils/securityGroupBackend'

/**
 * Outside-IT automation: creates or updates a mapping from a ticketing workflow
 * (`security_groups:write`; the key's organisation, no platform-administration roles). Backend
 * answer: `{ created, keyId, mapping }`; the audit entry is written by the backend.
 */
export default defineEventHandler(async (event) => {
  requirePresentedAutomationKey(event)
  return automationBackendFetch(event, 'mappings', { method: 'POST', body: toMappingWriteDto(await readBody(event)) })
})
