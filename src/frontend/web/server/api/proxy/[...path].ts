import { proxyToBackend, sanitizeProxyPath } from '../../utils/backendProxy'
import { assertModuleEnabled, moduleOfBackendPath } from '../../utils/featureFlags'

/**
 * Generic BFF → backend proxy: `/api/proxy/<path>` → `${BACKEND_API_URL}/api/v1/<path>`.
 * Path validation, session-derived tenant header and retry policy live in `backendProxy.ts`.
 * Module gating happens here, on the backend path actually forwarded (with or without `v1/`, decoded):
 * a disabled module's controllers answer 503 (docs/MODULE_ARCHITECTURE.md section 4C).
 */
export default defineEventHandler((event) => {
  const path = event.context.params?.path || ''
  const subPath = path.startsWith('v1/') ? path.slice(3) : path
  const module = moduleOfBackendPath(sanitizeProxyPath(subPath) ?? '')
  if (module) assertModuleEnabled(module)
  return proxyToBackend(event, 'v1', subPath, 'Proxy')
})
