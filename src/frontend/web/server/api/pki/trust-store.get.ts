import { defineEventHandler } from 'h3'
import { pkiBackend } from '../../utils/pkiBackend'
import { normalizeTrustedCa } from '../../../app/utils/pki'

/** The trust store (`trusted_ca_certificates`; private keys are never returned). ItAdministration. */
export default defineEventHandler(async (event) => {
  const rows = await pkiBackend<unknown[]>(event, 'trust-store')
  return (Array.isArray(rows) ? rows : []).map(normalizeTrustedCa)
})
