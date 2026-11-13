import { defineEventHandler } from 'h3'
import { pkiBackend } from '../../utils/pkiBackend'
import { normalizeIssuedCertificate } from '../../../app/utils/pki'

/** The active Heimdall issuing CA (the backend creates a self-signed root on first use). ItAdministration. */
export default defineEventHandler(async event => normalizeIssuedCertificate(await pkiBackend(event, 'root-ca')))
