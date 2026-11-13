import { defineEventHandler } from 'h3'
import { automationBackendFetch } from '../../../../utils/securityGroupBackend'

/**
 * Outside-IT automation: mappings visible to the key (`security_groups:read`), filtered by
 * `identityProvider`, `role`, `organizationId`. Backend answer: `{ count, keyId, data }`.
 */
export default defineEventHandler(event => automationBackendFetch(event, 'mappings'))
