import { defineEventHandler } from 'h3'
import { forwardPkiPublic } from '../../../utils/pkiPublicProxy'

/** Public CRL of the active Heimdall CA (`?ca=<thumbprint>`, `?format=pem`); anonymous, like the CA certificate. */
export default defineEventHandler(event => forwardPkiPublic(event, 'crl'))
