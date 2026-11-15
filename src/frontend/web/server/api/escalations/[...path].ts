import { defineEventHandler } from 'h3'
import { forwardEscalation } from '../../utils/escalationProxy'
import { routePath } from '../../utils/taskTrackingProxy'

/**
 * Escalation matrix, overview and ticket escalation (see `ESCALATION_ROUTES`), forwarded to the backend as the
 * signed-in user.
 */
export default defineEventHandler(event => forwardEscalation(event, routePath(event.context.params?.path)))
