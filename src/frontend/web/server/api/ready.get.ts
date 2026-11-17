import { defineEventHandler } from 'h3'
import { cachedTicketCount } from '../utils/ticketsStore'

// No check of the BFF machine store: it holds only the dev demo fleet and is empty in production by design.
export default defineEventHandler(async () => {
  const ticketCount = cachedTicketCount()
  const memoryUsage = process.memoryUsage()

  return {
    status: 'Ready',
    subsystem: 'heimdall-web-frontend',
    checks: {
      ticketsStore: ticketCount >= 0 ? 'Healthy' : 'Degraded',
      memory: {
        rssMb: Math.round(memoryUsage.rss / (1024 * 1024)),
        heapUsedMb: Math.round(memoryUsage.heapUsed / (1024 * 1024))
      }
    },
    timestamp: new Date().toISOString()
  }
})
