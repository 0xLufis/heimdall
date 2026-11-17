/**
 * Whether a ticket is still open: every status but Closed and Resolved, the backend's rule
 * (`MaintenanceTicket.IsOpen`). Plain module, imported by the app (utils/stationStatus.ts) and the BFF.
 */
export const ticketIsOpen = (status: string | null | undefined): boolean => status !== 'Closed' && status !== 'Resolved'
