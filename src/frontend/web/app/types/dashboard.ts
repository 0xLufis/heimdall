/** Operations dashboard (`GET /api/dashboard/summary`, computed in `server/utils/dashboardSummary.ts`). */

export interface DashboardTicketRow {
  id: string
  ticketNumber: string
  title: string
  status: string
  priority: string
  stationId: string | null
  stationName: string | null
  isLineStop: boolean
  isEscalated: boolean
  assignee: string | null
  createdAt: string
  slaDueAt: string | null
  /** Milliseconds until the SLA ends (negative: breached); null without an SLA. */
  slaRemainingMs: number | null
}

export interface DashboardStationRow {
  stationId: string
  stationName: string
  openTickets: number
  lineStops: number
  worstPriority: string
  oldestOpenAt: string
}

export interface DashboardTrendDay {
  /** YYYY-MM-DD: a calendar day of the summary's `timeZone`. */
  date: string
  opened: number
  resolved: number
}

export interface DashboardTicketSummary {
  counts: {
    open: number
    lineStops: number
    slaBreached: number
    slaDueSoon: number
    unassigned: number
    escalated: number
    awaitingClose: number
    assignedToMe: number
  }
  attention: DashboardTicketRow[]
  mine: DashboardTicketRow[]
  stations: DashboardStationRow[]
  trend: DashboardTrendDay[]
  /** IANA zone the trend days are calendar days of (the caller's organisation; UTC by default). */
  timeZone?: string
  /** Mean created -> resolved time of tickets resolved in the trend window, minutes; null without any. */
  meanTimeToResolveMinutes: number | null
  /** Mean reaction time (created -> first response) of those tickets, minutes; null without any. */
  meanReactionMinutes: number | null
}

export interface DashboardController {
  id: string
  name: string
  lastSeen: string | null
}

export interface DashboardControllerSummary {
  total: number
  online: number
  offline: DashboardController[]
  offlineCount: number
}

export interface DashboardSpareRow {
  id: string
  identifier: string
  name: string
  quantity: number
  minQuantity: number
  location: string | null
  stockAlertStatus: string
}

export interface DashboardSpareSummary {
  outOfStock: number
  lowStock: number
  items: DashboardSpareRow[]
}

/** `GET /api/dashboard/summary`: a section is null when its source could not be read. */
export interface DashboardSummaryResponse {
  tickets: (DashboardTicketSummary & { backendAvailable: boolean }) | null
  controllers: DashboardControllerSummary | null
  spares: DashboardSpareSummary | null
  generatedAt: string
}
