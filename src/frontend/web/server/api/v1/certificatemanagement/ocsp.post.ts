import { defineEventHandler } from 'h3'
import { forwardPkiPublic } from '../../../utils/pkiPublicProxy'

/** Public OCSP responder (RFC 6960 POST, `application/ocsp-request`); anonymous. */
export default defineEventHandler(event => forwardPkiPublic(event, 'ocsp'))
