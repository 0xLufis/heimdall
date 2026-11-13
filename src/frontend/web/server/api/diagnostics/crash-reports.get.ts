import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../utils/authz'
import { proxyToBackend } from '../../utils/backendProxy'

/**
 * Agent crash reports, newest first: `GET /api/diagnostics/crash-reports?clientPcId=&machineIdentifier=&limit=`
 * -> backend `GET /api/v1/DiagnosticSnapshot/crash-reports` (EndpointConfigManagement, scoped to the
 * session's organisation). Checked here too so a refused caller gets 403 without a backend round trip.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'EndpointConfigManagement')
  return proxyToBackend(event, 'v1/DiagnosticSnapshot', 'crash-reports', 'CrashReports')
})
