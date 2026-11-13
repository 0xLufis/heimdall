import { defineEventHandler } from 'h3'
import { forwardPkiPublic } from '../../../../utils/pkiPublicProxy'

/** OCSP over GET (RFC 6960 A.1: base64 DER request in the path); anonymous. */
export default defineEventHandler((event) => {
  const raw = event.context.params?.request
  const request = Array.isArray(raw) ? raw.join('/') : raw || ''
  return forwardPkiPublic(event, `ocsp/${request}`)
})
