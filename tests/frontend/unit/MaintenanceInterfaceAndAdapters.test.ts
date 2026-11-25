import { describe, it, expect, vi, beforeEach } from 'vitest'
import { RestFallbackMaintenanceProvider } from '~/services/maintenance/RestFallbackMaintenanceProvider'
import { ExternalEnterpriseMaintenanceAdapter } from '~/services/maintenance/ExternalEnterpriseMaintenanceAdapter'
import type { IMaintenanceService } from '~/types/maintenance'

describe('IMaintenanceService & Provider Architecture', () => {
  beforeEach(() => {
    vi.stubGlobal('$fetch', vi.fn().mockImplementation((url: string, opts?: any) => {
      // Tickets are created through the BFF only (it writes the backend first).
      if (url === '/api/tickets' && opts?.method === 'POST') {
        if (opts.body.title === 'Refused') {
          return Promise.reject(Object.assign(new Error('400'), { statusCode: 400, data: { message: "assignedTo 'Ghost' is not a known user." } }))
        }
        return Promise.resolve({ success: true, ticket: { id: 'tkt-new-1', title: opts.body.title, priority: opts.body.priority, status: 'Open', createdAt: new Date().toISOString() } })
      }
      // The list comes from the BFF only (no second route behind it).
      if (url.startsWith('/api/tickets')) {
        if (opts?.method === 'POST') {
          return Promise.resolve({
            id: 'tkt-new-1',
            title: opts.body.title,
            description: opts.body.description,
            priority: opts.body.priority,
            status: 'Open',
            createdAt: new Date().toISOString()
          })
        }
        return Promise.resolve([
          {
            id: 'tkt-1',
            ticketNumber: 'TKT-001',
            title: 'Spindle Bearing Overheating',
            status: 'Open',
            priority: 'Critical',
            machine: { name: 'OP10 Cell' },
            createdAt: new Date().toISOString()
          },
          {
            id: 'tkt-2',
            ticketNumber: 'TKT-002',
            title: 'KUKA Robot Axis Fault',
            status: 'InProgress',
            priority: 'High',
            machine: { name: 'OP20 Robot' },
            createdAt: new Date().toISOString()
          }
        ])
      }
      return Promise.resolve([])
    }))
  })

  it('implements IMaintenanceService contract in RestFallbackMaintenanceProvider', async () => {
    const provider = new RestFallbackMaintenanceProvider()
    try {
      const tickets = await provider.getTickets()

      expect(tickets.length).toBe(2)
      expect(tickets[0].id).toBe('tkt-1')
      expect(tickets[0].priority).toBe('Critical')
    } finally {
      provider.destroy()
    }
  })

  it('creates maintenance ticket using provider interface', async () => {
    const provider = new RestFallbackMaintenanceProvider()
    try {
      const created = await provider.createTicket({
        title: 'Conveyor Jam',
        priority: 'High',
        stationId: 'OP40'
      })

      expect(created.id).toBe('tkt-new-1')
      expect(created.title).toBe('Conveyor Jam')
      expect(created.status).toBe('Open')

      // A refusal reaches the caller; no second attempt through the backend proxy.
      await expect(provider.createTicket({ title: 'Refused', priority: 'High', stationId: 'OP40' })).rejects.toMatchObject({ statusCode: 400 })
      const calls = vi.mocked($fetch).mock.calls.map(c => `${(c[1] as any)?.method || 'GET'} ${c[0]}`)
      expect(calls.filter(c => c.startsWith('POST') && c.includes('/api/proxy/MaintenanceTicket'))).toHaveLength(0)
    } finally {
      provider.destroy()
    }
  })

  it('calculates metrics from live ticket data', async () => {
    const provider = new RestFallbackMaintenanceProvider()
    try {
      const metrics = await provider.getMetrics()

      expect(metrics.totalTickets).toBe(2)
      expect(metrics.openCount).toBe(1)
      expect(metrics.inProgressCount).toBe(1)
      expect(metrics.criticalCount).toBe(1)
    } finally {
      provider.destroy()
    }
  })

  it('supports pluggable ExternalEnterpriseMaintenanceAdapter', async () => {
    const enterpriseAdapter: IMaintenanceService = new ExternalEnterpriseMaintenanceAdapter({
      systemType: 'SAP_PM',
      endpointUrl: 'https://sap.enterprise.corp/api/pm'
    })

    const tkt = await enterpriseAdapter.createTicket({
      title: 'SAP Work Order Trigger',
      priority: 'Medium'
    })

    expect(tkt.ticketNumber).toContain('EXT-')
  })
})

// Review ssr-bff 4.2: a refused or failed ticket call is thrown, never retried through another route or answered
// with a local copy (a reserve was retried as a PATCH, a failed comment came back as an unsaved local comment).
describe('maintenance providers do not fall back on a failure', () => {
  it('throws a refused reserve, QR pickup and comment without a second call', async () => {
    const { HeimdallSignalRMaintenanceProvider } = await import('~/services/maintenance/HeimdallSignalRMaintenanceProvider')
    const refused = Object.assign(new Error('409'), { statusCode: 409, data: { statusMessage: 'Already reserved.' } })
    const fetchMock = vi.fn(async () => { throw refused })
    vi.stubGlobal('$fetch', fetchMock)
    for (const provider of [new RestFallbackMaintenanceProvider(), new HeimdallSignalRMaintenanceProvider()]) {
      fetchMock.mockClear()
      await expect(provider.reserveTicket('t-1', 'Tech')).rejects.toBe(refused)
      await expect(provider.qrPickup('t-1', 'Tech')).rejects.toBe(refused)
      await expect(provider.addComment('t-1', 'Tech', 'hi')).rejects.toBe(refused)
      await expect(provider.getTickets()).rejects.toBe(refused)
      expect(fetchMock).toHaveBeenCalledTimes(4)
      ;(provider as { destroy?: () => void }).destroy?.()
    }
  })

  it('reads a 404 as "no such ticket" and throws anything else', async () => {
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('404'), { statusCode: 404 }) }))
    const provider = new RestFallbackMaintenanceProvider()
    expect(await provider.getTicketById('t-x')).toBeNull()
    vi.stubGlobal('$fetch', vi.fn(async () => { throw Object.assign(new Error('403'), { statusCode: 403 }) }))
    await expect(provider.getTicketById('t-x')).rejects.toMatchObject({ statusCode: 403 })
    provider.destroy()
  })
})
