import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest'

// Workstation kiosks read their station through the backend's kiosk view
// (GET /api/v1/terminal/stations/{key}, BFF service key + workstation identity).
vi.mock('~~/server/utils/auth', () => ({ auth: { api: { getSession: vi.fn(async () => null) } } }))
vi.mock('~~/server/utils/db', () => ({ useDb: () => { throw new Error('no database in this test') } }))

import handler from '~~/server/api/terminal/machine/[id].get'
import { fetchTerminalStation, terminalTicketsFromStation, WORKSTATION_CERTIFICATE_HEADER } from '~~/server/utils/terminalBackend'
import { upsertTicketInStore, resetTicketsStore } from '~~/server/utils/ticketsStore'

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
    // Both are open: the line stop first (review terminal-22).
    expect(res.recentTickets.map((t: any) => t.ticketNumber)).toEqual(['TKT-000042', 'TKT-000043'])
    expect(res.recentTickets.find((t: any) => t.id === 't-2')).toMatchObject({ errorCode: 'ALM-GRIP', assignedTechnicianName: 'Anna', description: '', comments: [] })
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

  it('serves the backend\'s station even when a demo-fleet station has the same identifier (review terminal-08)', async () => {
    // STATION-OP10-01 is also the custom identifier of the BFF's demo "OP-10 CNC Machining Cell".
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-op10-0123456789abcdef@pc-9:STATION-OP10-01'
    answer = () => ({ ...VIEW, id: STATION, name: 'Real OP10 press', customIdentifier: 'STATION-OP10-01' })
    const res: any = await handler(event('STATION-OP10-01', { 'x-terminal-token': 'ws-op10-0123456789abcdef' }))
    expect(res.machine).toMatchObject({ id: STATION, name: 'Real OP10 press', customIdentifier: 'STATION-OP10-01', controllers: [] })
    expect(JSON.stringify(res)).not.toContain('IPC-EDGE-CONTROLLER')
  })

  it('decodes the station id once: identifiers with spaces or accents reach the backend encoded once (review terminal-21)', async () => {
    process.env.HEIMDALL_TERMINAL_TOKENS = 'ws-pres-0123456789abcdef@pc-9:PRÉS-01|LINE 1-OP10'
    // h3 hands the route param over as the raw path segment.
    for (const [raw, decoded] of [['PR%C3%89S-01', 'PRÉS-01'], ['LINE%201-OP10', 'LINE 1-OP10']] as const) {
      calls = []
      answer = () => ({ ...VIEW, customIdentifier: decoded })
      const res: any = await handler(event(raw, { 'x-terminal-token': 'ws-pres-0123456789abcdef' }))
      expect(calls[0]!.url).toBe(`http://backend.test/api/v1/terminal/stations/${encodeURIComponent(decoded)}`)
      expect(res.machine.customIdentifier).toBe(decoded)
    }
  })

  it('asks the backend once per poll: no automatic retry of the station view (review terminal-11)', async () => {
    await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    expect(calls[0]!.opts).toMatchObject({ retry: 0, timeout: 8000 })
  })

  it('reports machine type and line only as the backend knows them, null otherwise (review terminal-16)', async () => {
    const unknown: any = await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    expect(unknown.machine).toMatchObject({ machineType: null, groupId: null, lineGroupId: null, lineName: null })
    expect(JSON.stringify(unknown)).not.toMatch(/General Industrial|"Line 1"/)

    answer = () => ({ ...VIEW, machineType: 'Press', groupId: 'Line 9', lineGroupId: '99999999-0000-4000-8000-000000000009', lineName: 'Line 9 Assembly' })
    const known: any = await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    expect(known.machine).toMatchObject({ machineType: 'Press', groupId: 'Line 9', lineGroupId: '99999999-0000-4000-8000-000000000009', lineName: 'Line 9 Assembly' })
  })

  it('a refused service key or a 400 from the station view is a server configuration error, not the kiosk\'s 401 or a 404 (review terminal-17)', async () => {
    const error = vi.spyOn(console, 'error').mockImplementation(() => {})
    answer = () => Object.assign(new Error('401'), { statusCode: 401, response: { status: 401 }, data: { code: 3001, codeName: 'InvalidCredentials', message: 'X-Heimdall-Service-Key is missing or wrong.' } })
    await expect(handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 500 })
    answer = () => Object.assign(new Error('400'), { statusCode: 400, response: { status: 400 }, data: { title: 'The value \'pc-9\' is not valid.' } })
    await expect(handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 500 })
    expect(error).toHaveBeenCalled()
    // The workstation's own refusals keep their meaning.
    answer = () => Object.assign(new Error('401'), { statusCode: 401, response: { status: 401 }, data: { code: 2001, codeName: 'ClientPcNotFound', message: 'The workstation is not a registered controller.' } })
    await expect(handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))).rejects.toMatchObject({ statusCode: 401 })
  })

  it('lists the open tickets as active and fills with closed ones, from isOpen or else the status (review terminal-22)', () => {
    const t = (id: string, hour: number, over: Record<string, unknown>) => ({ ...VIEW.recentTickets[0], id, ticketNumber: id, createdAt: `2026-11-13T${String(hour).padStart(2, '0')}:00:00Z`, ...over })
    const station = {
      ...VIEW,
      recentTickets: [
        ...[11, 10, 9, 8, 7].map(h => t(`closed-${h}`, h, { status: 'Closed', isOpen: false, isLineStop: false })),
        t('stop-06', 6, { status: 'Open', isOpen: true, isLineStop: true }),
        // An older backend without isOpen: read from the status.
        t('resolved-05', 5, { status: 'Resolved', isLineStop: false }),
        t('pending-04', 4, { status: 'Pending', isLineStop: false })
      ]
    }
    const views = terminalTicketsFromStation(station as any, 5)
    expect(views.map(v => [v.id, v.isOpen])).toEqual([['stop-06', true], ['pending-04', true], ['closed-11', false], ['closed-10', false], ['closed-9', false]])
    // Every open ticket stays listed, whatever the limit.
    expect(terminalTicketsFromStation(station as any, 1).map(v => v.id)).toEqual(['stop-06', 'pending-04'])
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

  it('shows what the ticket view needs from the station view itself, not from the BFF cache (review terminal-07)', async () => {
    const T2 = '0a1b2c3d-4e5f-4a6b-8c7d-000000000002'
    answer = () => ({
      ...VIEW,
      recentTickets: [{
        ...VIEW.recentTickets[0], id: T2,
        description: 'Gripper loses parts at nest 2.', issueType: 'Maintenance', createdBy: 'terminal:IPC-L09-OP70',
        externalOperatorName: 'Olga', qrScannedAt: '2026-11-13T09:20:00Z', startedAt: '2026-11-13T09:25:00Z', resolvedAt: null,
        latestComments: [
          { author: 'Anna', content: 'Spare gripper ordered', createdAt: '2026-11-13T09:40:00Z' },
          { author: 'Anna', content: 'On site', createdAt: '2026-11-13T09:21:00Z' }
        ]
      }]
    })
    // A cached copy (another partition, stale) must not leak into the kiosk's view of the ticket.
    upsertTicketInStore({ id: T2, organizationId: 'org-a', ticketNumber: 'TKT-000043', title: 'old', description: 'stale cached text', status: 'Open', priority: 'High', createdAt: '2026-11-13T09:00:00Z', comments: [] } as any)
    const res: any = await handler(event('LINE9-OP70', { 'x-terminal-token': 'ws-op70-0123456789abcdef' }))
    expect(res.recentTickets[0]).toMatchObject({
      id: T2, title: 'Gripper slip', description: 'Gripper loses parts at nest 2.', issueType: 'Maintenance',
      reportedByUserName: 'Olga', qrScannedAt: '2026-11-13T09:20:00Z', startedAt: '2026-11-13T09:25:00Z', resolvedAt: null,
      comments: [{ authorName: 'Anna', content: 'Spare gripper ordered', createdAt: '2026-11-13T09:40:00Z' }, { authorName: 'Anna', content: 'On site' }]
    })
    expect(JSON.stringify(res.recentTickets)).not.toContain('stale cached text')
  })

  it('keeps a check-in the backend does not report unknown, and one it reports as missing null', () => {
    const views = terminalTicketsFromStation({
      ...VIEW,
      telemetry: null,
      recentTickets: [
        { ...VIEW.recentTickets[0], qrScannedAt: null, createdBy: 'terminal:IPC-L09-OP70' },
        { ...VIEW.recentTickets[1] }
      ]
    } as any, 5)
    expect(views.find(v => v.id === 't-2')).toMatchObject({ qrScannedAt: null, reportedByUserName: 'terminal:IPC-L09-OP70', description: '', comments: [] })
    expect(views.find(v => v.id === 't-1')!.qrScannedAt).toBeUndefined()
  })

  it('parses an older station view without the new ticket fields as unknown', async () => {
    const station = await fetchTerminalStation(null, { clientPcId: 'pc-9' }, 'LINE9-OP70')
    expect(station!.recentTickets[0]).toMatchObject({ id: 't-2', title: 'Gripper slip' })
    for (const field of ['description', 'qrScannedAt', 'startedAt', 'resolvedAt', 'latestComments', 'externalOperatorName']) {
      expect(station!.recentTickets[0]![field as keyof typeof station.recentTickets[0]]).toBeUndefined()
    }
  })
})
