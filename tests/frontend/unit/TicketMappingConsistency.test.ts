import { describe, it, expect, vi } from 'vitest'

vi.mock('~~/server/utils/authProfiles', () => ({ ensureBetterAuthProfile: vi.fn(async () => undefined) }))

import { HeimdallSignalRMaintenanceProvider } from '~/services/maintenance/HeimdallSignalRMaintenanceProvider'
import { backendTicketNumber } from '~/utils/backendTicketFields'
import { mapBackendTicketToStore } from '~~/server/utils/ticketsStore'

/** The BFF list and SignalR pushes read the same backend ticket the same way (one shared mapper module). */
describe('backend ticket mapping is the same on the BFF and in the SignalR provider', () => {
  const raw = { id: 'abcdef12-0000-4000-8000-000000000001', title: 'Spindle', status: 'Pending', priority: 'High', pendingReason: 1, escalationHandoverState: 2 }

  it('derives one ticket number for a backend ticket without one', () => {
    vi.stubGlobal('useRuntimeConfig', () => ({ public: { signalrHubUrl: '/hubs/maintenance' } }))
    const provider = new HeimdallSignalRMaintenanceProvider('http://localhost:5099/hubs/maintenance')
    const pushed = (provider as unknown as { normalizeTicket(r: unknown): { ticketNumber: string; pendingReason?: string | null; escalationHandoverState?: string | null } }).normalizeTicket(raw)
    const listed = mapBackendTicketToStore(raw)

    expect(backendTicketNumber(raw.id)).toBe('TKT-ABCDEF12')
    // Before: the provider used the lower-case id prefix, so a pushed update showed another number.
    expect(pushed.ticketNumber).toBe(listed.ticketNumber)
    // Numeric enums on the wire become names on both sides (the provider kept the raw number).
    expect(pushed.pendingReason).toBe('Parts')
    expect(listed.pendingReason).toBe('Parts')
    expect(pushed.escalationHandoverState).toBe('HandOff')
    expect(listed.escalationHandoverState).toBe('HandOff')
    vi.unstubAllGlobals()
  })
})
