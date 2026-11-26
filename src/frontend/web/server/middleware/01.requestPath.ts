import { createError, defineEventHandler } from 'h3'
import { routedPath, unsafeRoutedPathReason } from '~~/server/utils/requestPath'

/**
 * 400 before routing for an `/api` or `/hubs` path whose meaning depends on who parses it (dot segments, encoded
 * separators, backslashes; server/utils/requestPath.ts). The module gate (02) and the session guard (03) then decide
 * on the same path the router matches. Pages and static files are not affected (the SPA's own routes may carry an
 * encoded `/` in an id).
 */
export default defineEventHandler((event) => {
  const path = routedPath(event)
  const lower = path.toLowerCase()
  if (!(lower === '/api' || lower.startsWith('/api/') || lower === '/hubs' || lower.startsWith('/hubs/'))) return
  const reason = unsafeRoutedPathReason(path)
  if (reason) throw createError({ statusCode: 400, statusMessage: `Invalid request path: ${reason}.` })
})
