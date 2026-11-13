import { defineEventHandler } from 'h3'
import { pkiBackend } from '../../utils/pkiBackend'
import { normalizeIssuedCertificate } from '../../../app/utils/pki'

/** Issued user and computer certificates (`client_certificates`), newest first. ItAdministration. */
export default defineEventHandler(async (event) => {
  const rows = await pkiBackend<unknown[]>(event, '')
  return (Array.isArray(rows) ? rows : []).map(normalizeIssuedCertificate)
})
