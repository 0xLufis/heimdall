import { defineEventHandler } from 'h3'
import { getAuthenticatedUser } from '../../utils/authHelper'
import { backendFetch } from '../../utils/backendFetch'
import { loadTicketsForCaller, ticketCallerFor } from '../../utils/ticketAccess'
import { loadRegistryPage, parseRegistryQuery } from '../../utils/inventoryRegistryBackend'
import type { DashboardSummaryResponse } from '../../../app/types/dashboard'
import { activeTimeZone } from '../../utils/organizationTimeZone'
import { summarizeControllers, summarizeTickets, LIST_LIMIT } from '../../utils/dashboardSummary'

/**
 * The operations dashboard: `GET /api/dashboard/summary` -> `{ tickets, controllers, spares, generatedAt }`.
 * `tickets.trend` counts per calendar day of `tickets.timeZone` (the caller's organisation, `UTC` by default).
 * Every source is read as the caller (tenant filters apply) and independently: a section whose source
 * fails is `null` (the page says so) instead of failing the whole dashboard.
 */
export default defineEventHandler(async (event): Promise<DashboardSummaryResponse> => {
  const user = await getAuthenticatedUser(event, true)
  const now = Date.now()

  const [tickets, controllers, spares] = await Promise.all([
    (async () => {
      // Trend days are calendar days of the caller's organisation (UTC by default); the summary names the zone.
      const [{ tickets: list, backendAvailable }, timeZone] = await Promise.all([
        loadTicketsForCaller(await ticketCallerFor(event)),
        activeTimeZone(event)
      ])
      return { ...summarizeTickets(list, { id: user.id, name: user.name }, now, timeZone), backendAvailable }
    })().catch(() => null),
    backendFetch<Array<Record<string, unknown>>>(event, 'ClientPc')
      .then(list => summarizeControllers(Array.isArray(list) ? list : [], now))
      .catch(() => null),
    (async () => {
      // Bulk spares at or below their minimum, depleted first. Serialized items are never "low".
      const [depleted, low] = await Promise.all(['out_of_stock', 'low_stock'].map(stockAlert =>
        loadRegistryPage(event, parseRegistryQuery({ stockAlert, limit: LIST_LIMIT, sort: 'stock', dir: 'asc' }))))
      const items = [...depleted!.items, ...low!.items].slice(0, LIST_LIMIT).map(p => ({
        id: p.id,
        identifier: p.customIdentifier,
        name: p.name,
        quantity: p.quantity,
        minQuantity: p.minQuantity,
        location: p.location || null,
        stockAlertStatus: p.stockAlertStatus
      }))
      return { outOfStock: depleted!.total, lowStock: low!.total, items }
    })().catch(() => null)
  ])

  return { tickets, controllers, spares, generatedAt: new Date(now).toISOString() }
})
