import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Workstation kiosks read their station through the backend's kiosk view
// (GET /api/v1/terminal/stations/{key}, BFF service key + workstation identity).
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => null) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import handler from '~~/server/api/terminal/machine/[id].get'
import { fetchTerminalStation, terminalTicketsFromStation, WORKSTATION_CERTIFICATE_HEADER } from '~~/server/utils/terminalBackend'
import { resetTicketsStore } from '~~/server/utils/ticketsStore'

const ORIGINAL_ENV = { ...process.env }
const KEY = 'svc-key-0123456789abcdef0123456789abcdef'
const STATION = '30303030-3030-4030-8030-303030303030'
const VIEW = {
  id: STATION,
  name: 'Backend-only OP70',
  customIdentifier: 'LINE9-OP70',
  status: 'active',
  operationalState: 'Running',
  workstationId: 'pc-9',
  workstationHostname: 'IPC-L09-OP70',
  recentTickets: [
    { id: 't-2', ticketNumber: 'TKT-000043', title: 'Gripper slip', status: 'Pending', priority: 'High', isLineStop: false, alarmCode: 'ALM-GRIP', assignedTo: 'Anna', createdAt: '2026-11-13T09:00:00Z' },
    { id: 't-1', ticketNumber: 'TKT-000042', title: 'Light curtain', status: 'Open', priority: 'Critical', isLineStop: true, alarmCode: null, assignedTo: null, createdAt: '2026-11-13T08:00:00Z' }
  ]
}

let calls: Array<{ url: string; opts: any }> = []
let answer: (url: string) => any

function event(id: string, headers: Record<string, string>) {
  return {
    context: { params: { id } },
    method: 'GET',
    headers: new Headers(headers),
    node: { req: { headers, method: 'GET', url: `/api/terminal/machine/${id}` }, res: {} },
    path: `/api/terminal/machine/${id}`
  } as any
}

beforeEach(() => {
  resetTicketsStore()
  calls = []
  answer = () => VIEW
  process.env.BACKEND_API_URL = 'http://backend.test'
  process.env.HEIMDALL_BFF_SERVICE_KEY = KEY
  process.env.NODE_ENV = 'development'
  delete process.env.HEIMDALL_ENABLE_DEV
  process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op70-0123456789abcdef@pc-9:LINE9-OP70'
  vi.stubGlobal('$fetch', vi.fn(async (url: string, opts: any) => {
    calls.push({ url, opts })
    const res = answer(url)
    if (res instanceof Error) throw res
    return res
  }))
})
afterEach(() => {
  process.env = { ...ORIGINAL_ENV }
  vi.unstubAllGlobals()
})

describe('kiosk station view from the backend', () => {
  it('opens a backend-only station and lists its newest backend tickets with their numbers', async () => {
    const res: any = await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    expect(calls[0]).toMatchObject({ url: 'http://backend.test/api/v1/terminal/stations/LINE9-OP70', opts: { headers: { 'X-Heimdall-Service-Key': KEY }, query: { clientPcId: 'pc-9' } } })
    expect(res.machine).toMatchObject({ id: STATION, name: 'Backend-only OP70', customIdentifier: 'LINE9-OP70', status: 'active' })
    expect(res.recentTickets.map((t: any) => t.ticketNumber)).toEqual(['TKT-000043', 'TKT-000042'])
    expect(res.recentTickets[0]).toMatchObject({ errorCode: 'ALM-GRIP', assignedTechnicianName: 'Anna', description: '', comments: [] })
    expect(res.workstation).toMatchObject({ workstationId: 'pc-9', workstationHostname: 'IPC-L09-OP70', authenticatedVia: 'WorkstationToken' })
  })

  it('serves the station\'s real telemetry snapshot from the backend, nothing generated (review terminal-03)', async () => {
    const telemetry = {
      state: 'STALE', lastDataAt: '2026-11-17T08:05:00Z', cycleTimeMs: 0, spindleRpm: null, temperatureC: 41.5,
      vibrationMmS: null, powerKw: null, totalPartsProduced: 4211, scrapParts: 0, oee: null
    }
    answer = () => ({ ...VIEW, telemetry })
    const first: any = await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    const second: any = await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    expect(first.telemetry).toEqual(telemetry)
    // The same snapshot gives the same answer: no random or time-derived values.
    expect(second.telemetry).toEqual(first.telemetry)
    for (const invented of ['plcState', 'hydraulicPressureBar', 'productionCount', 'partDefectCount', 'feedRatePercentage', 'heartbeatTimestamp']) {
      expect(first.telemetry).not.toHaveProperty(invented)
    }
  })

  it('keeps a station status the backend does not report unknown instead of active (review terminal-04)', async () => {
    answer = () => ({ ...VIEW, status: null })
    expect(((await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))) as any).machine.status).toBeNull()
  })

  it('answers telemetry null when the backend has no snapshot or does not send the field', async () => {
    answer = () => ({ ...VIEW, telemetry: null })
    expect(((await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))) as any).telemetry).toBeNull()
    answer = () => VIEW
    expect(((await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))) as any).telemetry).toBeNull()
  })

  it('passes the backend\'s refusal on (station not bound to this workstation)', async () => {
    answer = () => Object.assign(new Error('403'), { response: { status: 403 }, data: { message: 'The station is not bound to this workstation.' } })
    await expect(handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 403 })
  })

  it('404s a backend-only station while the backend is unreachable (nothing cached to show)', async () => {
    answer = () => new Error('ECONNREFUSED')
    await expect(handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 404 })
  })

  it('sends a certificate kiosk\'s verified PEM URL-encoded in the workstation certificate header', async () => {
    const pem = '-----BEGIN CERTIFICATE-----\nMIIB\n-----END CERTIFICATE-----\n'
    await fetchTerminalStation(null, { certificatePem: pem, clientPcId: 'pc-9' }, 'LINE9-OP70')
    expect(calls[0].opts.headers[WORKSTATION_CERTIFICATE_HEADER]).toBe(encodeURIComponent(pem))
    expect(calls[0].opts.query).toEqual({})
    await expect(fetchTerminalStation(null, {}, 'LINE9-OP70')).rejects.toMatchObject({ statusCode: 401 })
  })

  it('fills the summary from a cached view of the same ticket and caps the list', () => {
    const station = { ...VIEW, recentTickets: VIEW.recentTickets.map(t => ({ ...t })) }
    const cached = [{ id: 't-2', ticketNumber: 'TKT-000043', title: 'old', status: 'Pending', priority: 'High', createdAt: '', description: 'Gripper loses parts', isLineStop: false, pendingReason: 'Parts', comments: [{ authorName: 'A', content: 'ordered', createdAt: '' }] }]
    const views = terminalTicketsFromStation(station as any, cached as any, 1)
    expect(views).toHaveLength(1)
    expect(views[0]).toMatchObject({ title: 'Gripper slip', description: 'Gripper loses parts', pendingReason: 'Parts', comments: [{ content: 'ordered' }] })
  })
})
