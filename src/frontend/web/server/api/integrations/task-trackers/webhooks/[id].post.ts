import { createError, defineEventHandler } from 'h3'
import { proxyToBackendAnonymous } from '../../../../utils/backendProxy'
import { isGuidString } from '../../../../utils/taskTrackingProxy'

/**
 * Inbound status webhook of a task tracker (Jira, generic), so trackers can use the public web
 * origin: forwarded unchanged (raw body, signature headers, `?secret=`) to the backend, which
 * authenticates it with the connection's secret and refuses it without one. Public in the API
 * guard (`PUBLIC_API_ROUTES`); no caller credentials are forwarded (`proxyToBackendAnonymous`).
 */
export default defineEventHandler((event) => {
  const id = event.context.params?.id
  if (!isGuidString(id)) throw createError({ statusCode: 404, statusMessage: 'Unknown webhook.' })
  return proxyToBackendAnonymous(event, 'v1/integrations/task-trackers/webhooks', id.toLowerCase(), 'TaskTrackerWebhook')
})
