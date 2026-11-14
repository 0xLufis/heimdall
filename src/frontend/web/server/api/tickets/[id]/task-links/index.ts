import { defineEventHandler } from 'h3'
import { forwardTicketTaskLinks } from '../../../../utils/taskTrackingProxy'

/** `GET|POST /api/tickets/{id}/task-links`: the ticket's linked tasks (with closure state) / link a task. */
export default defineEventHandler(event => forwardTicketTaskLinks(event, ''))
