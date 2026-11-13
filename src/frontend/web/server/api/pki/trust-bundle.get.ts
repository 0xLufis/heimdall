import { defineEventHandler, setHeader } from 'h3'
import { pkiBackend } from '../../utils/pkiBackend'

/**
 * PEM bundle of the trusted CA certificates (Active and Superseded), the value agents need as
 * `TrustedCaCertificatesPem`. Public data in the backend; the BFF still serves it to signed-in
 * IT administrators only, like the rest of `/api/pki`.
 */
export default defineEventHandler(async (event) => {
  const pem = await pkiBackend<string>(event, 'trust-bundle', { responseType: 'text' })
  setHeader(event, 'Content-Type', 'application/x-pem-file; charset=utf-8')
  setHeader(event, 'Cache-Control', 'no-store')
  return typeof pem === 'string' ? pem : ''
})
