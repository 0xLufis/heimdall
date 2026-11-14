import { defineEventHandler, getQuery } from 'h3'
import { loadTicketPage, parseTicketPageQuery } from '../../utils/ticketPages'

/**
 * One page of the caller's tickets: `GET /api/tickets/page?status=&priority=&group=&q=&sort=&dir=&cursor=&limit=`
 * -> `{ items, nextCursor, total, countsByStatus, pagedBy }` (see `utils/ticketPages.ts`).
 */
export default defineEventHandler(async (event) => loadTicketPage(event, parseTicketPageQuery(getQuery(event))))
