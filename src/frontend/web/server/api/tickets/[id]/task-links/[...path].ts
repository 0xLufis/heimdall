import { defineEventHandler } from 'h3'
import { forwardTicketTaskLinks, routePath } from '../../../../utils/taskTrackingProxy'

/**
 * Ticket task links: `POST create`, `POST refresh`, `PATCH {linkId}`, `DELETE {linkId}`,
 * `POST {linkId}/refresh` (see `TICKET_TASK_LINK_ROUTES`).
 */
export default defineEventHandler(event => forwardTicketTaskLinks(event, routePath(event.context.params?.path)))
