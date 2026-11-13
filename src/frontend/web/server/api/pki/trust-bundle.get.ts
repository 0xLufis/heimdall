import { defineEventHandler, setHeader } from 'h3'
import { backendFetch } from '../../utils/backendFetch'

/**
 * PEM bundle of the trusted CA certificates (Active and Superseded), the value agents need as
 * `TrustedCaCertificatesPem`. Public data (the backend serves it anonymously); the BFF serves it to
 * any signed-in caller, so engineers configuring an agent can load it as well as IT administrators.
 */
export default defineEventHandler(async (event) => {
  const pem = await backendFetch<string>(event, 'certificatemanagement/trust-bundle', { responseType: 'text' })
  setHeader(event, 'Content-Type', 'application/x-pem-file; charset=utf-8')
  setHeader(event, 'Cache-Control', 'no-store')
  return typeof pem === 'string' ? pem : ''
})
