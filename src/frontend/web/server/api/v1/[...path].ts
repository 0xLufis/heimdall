import { defineEventHandler } from 'h3'
import { BACKEND_FETCH_TIMEOUT_MS } from '../../utils/backendError'
import { PASS_THROUGH_MAX_BODY_BYTES, passThroughToBackend } from '../../utils/backendPassThrough'

/**
 * `/api/v1/**` on the web origin -> the .NET backend's `/api/v1/**`, unchanged: how the browser reaches the backend
 * when the frontend container is the only published port, and in `nuxi dev`. With the documented reverse proxy in
 * front, `/api/v1/` never reaches Nitro. The backend authenticates (session cookie), guards against cross-site
 * requests, gates disabled modules and scopes the tenant itself; this handler adds no credential
 * (server/utils/backendPassThrough.ts). It is outside the BFF's session guard (server/middleware/03.apiAuth.ts).
 *
 * Nitro routes with a more specific path win over this catch-all: the external-caller routes
 * `v1/automation/*` (automation API key) and `v1/certificatemanagement/{crl,ocsp}` (anonymous PKI) stay BFF routes.
 */
export default defineEventHandler(event =>
  passThroughToBackend(event, 'api/v1', event.context.params?.path, {
    maxBodyBytes: PASS_THROUGH_MAX_BODY_BYTES,
    readTimeoutMs: BACKEND_FETCH_TIMEOUT_MS,
    label: 'api/v1'
  })
)
