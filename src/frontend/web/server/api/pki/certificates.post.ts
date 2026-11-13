import { defineEventHandler, setHeader } from 'h3'
import { pkiBackend, pkiBody, refuse } from '../../utils/pkiBackend'
import { buildIssueRequest, normalizeIssueResult } from '../../../app/utils/pki'

/**
 * Issues a user or computer certificate from the active Heimdall CA. With a CSR the requester keeps
 * its key; without one the backend returns the generated key once as PKCS#12 with a random password
 * (never stored), so the answer must not be cached. ItAdministration.
 */
export default defineEventHandler(async (event) => {
  const built = buildIssueRequest(await pkiBody(event))
  if ('problem' in built) refuse(built.problem)
  const request = (built as { request: unknown }).request
  const issued = await pkiBackend(event, 'issue', { method: 'POST', body: request })
  setHeader(event, 'Cache-Control', 'no-store')
  return normalizeIssueResult(issued)
})
