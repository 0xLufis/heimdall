import type { TicketMetrics } from '~/types/maintenance'
import { countdown } from './escalationMatrix'
import { currentAppLocale, translate } from '~/composables/useAppI18n'

/**
 * Ticket SLA figures come from the backend: due dates are set on creation (`TicketSlaPolicy` by
 * priority) and compliance is computed over stored tickets in `GET /api/v1/analytics/fleet-summary`
 * (`slaCompliancePercentage`, `slaWarnings`, `maintenanceBacklog.criticalBreached`). The web app
 * never computes a due date or a compliance percentage of its own.
 */

/** An open ticket past its due date (`Breached`) or in the last quarter of its window (`AtRisk`). */
export interface SlaWarning {
  ticketId: string
  title: string
  priority: string
  machineId?: string | null
  machineName?: string | null
  slaDueAt: string
  /** Negative once breached. */
  minutesRemaining: number
  state: 'Breached' | 'AtRisk' | string
}

/** The SLA part of the backend's fleet summary. */
export interface ServerSlaSummary {
  /** Null when no ticket in the window carries a due date. */
  compliancePercentage: number | null
  /** Open tickets past their due date. */
  breachedOpenCount: number
  warnings: SlaWarning[]
  warningTotal: number
}

/** Picks the SLA fields from a fleet-summary answer; null for anything that is not one. */
export function serverSlaFromFleetSummary(raw: unknown): ServerSlaSummary | null {
  if (!raw || typeof raw !== 'object') return null
  const r = raw as Record<string, any>
  if (!('slaCompliancePercentage' in r) && !('slaWarnings' in r)) return null
  const pct = typeof r.slaCompliancePercentage === 'number' ? Math.round(r.slaCompliancePercentage * 10) / 10 : null
  const warnings: SlaWarning[] = Array.isArray(r.slaWarnings) ? r.slaWarnings : []
  return {
    compliancePercentage: pct,
    breachedOpenCount: Number(r.maintenanceBacklog?.criticalBreached ?? warnings.filter(w => w.state === 'Breached').length) || 0,
    warnings,
    warningTotal: typeof r.slaWarningTotal === 'number' ? r.slaWarningTotal : warnings.length
  }
}

/**
 * Ticket metrics with the backend's SLA figures. Without a server summary (backend unreachable)
 * compliance is unknown (`null`) and overdue counts the tickets past their server-set due date.
 */
export function withServerSla(metrics: TicketMetrics, sla: ServerSlaSummary | null, tickets: Array<{ slaDueAt?: string | null; status: string }> = [], now = Date.now()): TicketMetrics {
  if (sla) return { ...metrics, slaCompliancePercent: sla.compliancePercentage, overdueCount: sla.breachedOpenCount }
  const overdue = tickets.filter(t => t.slaDueAt && Date.parse(t.slaDueAt) < now && t.status !== 'Resolved' && t.status !== 'Closed').length
  return { ...metrics, slaCompliancePercent: null, overdueCount: overdue }
}

/**
 * The SLA line of a ticket card: "due in 23 h" / "overdue 2 d 17 h" from the server-set `slaDueAt`.
 * Null for a ticket without a due date and for resolved or closed tickets (their SLA is settled).
 */
export function ticketSlaCountdown(
  ticket: { slaDueAt?: string | null; status: string },
  now = Date.now()
): { text: string; overdue: boolean } | null {
  if (!ticket.slaDueAt || ticket.status === 'Resolved' || ticket.status === 'Closed') return null
  const c = countdown(ticket.slaDueAt, now)
  if (!c.text) return null
  const locale = currentAppLocale()
  if (c.minutes !== null && Math.abs(c.minutes) < 1) return { text: translate(locale, 'tickets.sla.dueNow'), overdue: c.overdue }
  return { text: translate(locale, c.overdue ? 'tickets.sla.overdue' : 'tickets.sla.due', { text: c.text }), overdue: c.overdue }
}
