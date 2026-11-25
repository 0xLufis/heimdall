import { defineEventHandler, getQuery } from 'h3'
import { listSparePartPolicies, sparePartsReporting, withCoverage } from '../../../utils/partsCatalogueBackend'

/**
 * Machine spare-part policies (backend catalogue, `?machineId=&partId=`) with the calculated
 * requirement, stock and coverage (the backend's, for policies whose part is a backend inventory item),
 * and the totals.
 */
export default defineEventHandler(async (event) => {
  const query = getQuery(event)
  const text = (v: unknown) => (typeof v === 'string' && v.trim() ? v.trim() : undefined)
  const policies = await listSparePartPolicies(event, { machineId: text(query.machineId), partId: text(query.partId) })
  const spareParts = policies.map(p => withCoverage(p))
  return { success: true, spareParts, reporting: sparePartsReporting(spareParts) }
})
