import { defineEventHandler, setResponseStatus } from 'h3'
import { crossSiteRequestRefusal } from '~~/server/utils/crossSiteRequest'
import { routedPath } from '~~/server/utils/requestPath'

/** `ErrorCode.CrossSiteRequestRejected`: the same body the backend answers, so the app shows the same message. */
const CROSS_SITE_REQUEST_REJECTED = 3017

/**
 * CSRF protection for the BFF's own routes (server/utils/crossSiteRequest.ts): an unsafe request that relies on the
 * session cookie (or, in dev builds, on the synthetic dev administrator) and does not come from the app's own or an
 * allowed origin is answered 403 with the backend's `CrossSiteRequestRejected` error. Runs after the session guard,
 * so an anonymous request still gets its 401 first; reuses that request's session lookup.
 */
export default defineEventHandler(async (event) => {
  const path = routedPath(event)
  const refusal = await crossSiteRequestRefusal(event, path)
  if (!refusal) return
  console.warn(`[cross-site] refused ${event.method} ${path}: ${refusal}`)
  setResponseStatus(event, 403, 'Cross-site request refused')
  return {
    code: CROSS_SITE_REQUEST_REJECTED,
    codeName: 'CrossSiteRequestRejected',
    message: 'Cross-site request refused: the request did not come from the web app\'s origin.',
    details: refusal
  }
})
